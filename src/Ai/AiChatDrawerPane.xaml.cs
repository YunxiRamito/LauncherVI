using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane : UserControl
{
    private const double DefaultPaneWidth = 400;
    private double _paneWidth = DefaultPaneWidth;

    private AiChatOrchestrator _orchestrator = null!;
    private Mcp.McpToolExecutor _tools = null!;
    private LauncherAiSettings _settings = LauncherAiSettings.Defaults;
    private AiQuotaStatus? _lastQuota;
    private CancellationTokenSource? _quotaRequest;
    private CancellationTokenSource? _skillPreparation;
    private bool OfficialPaused => _settings.Mode == AiServiceMode.Official && LauncherOnlineStatus.AccountsDisabled;
    private string IpDisabledHint => T("aiIpDisabled", "IP 直连时官方 AI 不可用，请切换到域名线路。");
    private Func<string, string> _text = static key => key;

    private bool _isOpen;
    private bool _isClosing;
    private bool _isStreaming;
    private string _activityLanguage = "zh-CN";
    private readonly DispatcherQueueTimer _activityTimer;
    private int _tailFrame;
    private TextBlock? _statusTarget;
    private string _nextStatus = string.Empty;
    private long _statusStart;
    private bool _fadingStatus;
    private readonly LinearGradientBrush _statusSweep = new() { StartPoint = new(0, 0), EndPoint = new(1, 0) };
    private bool _activityActive;
    private Storyboard? _activityStoryboard;
    private int _activityAnimationGeneration;
    private bool _suppressActivityTerminal;
    private bool _reduceMotion;
    private bool _highContrast;
    private AppearanceMotionEffects _motionEffects = AppearanceMotionEffects.Full;
    private SolidColorBrush? _paneSpeedTint;
    private bool _introSeen;
    private Storyboard? _introStoryboard;
    private Storyboard? _activeStoryboard;
    private int _animationGeneration;
    private Control? _returnFocus;
    private bool _restoreFocusOnDismiss = true;
    private readonly List<AiComposerAttachment> _pendingAttachments = [];
    private CancellationTokenSource? _turnCts;
    private string _statusActionKind = "settings";
    private AiErrorContext? _pendingErrorContext;
    private static AiNoticeStore NoticeStore => new(Path.Combine(LauncherPaths.DataDir, "ai-notices"));
    private bool _officialAcknowledged;
    private bool NeedsAcknowledgement => _settings.Mode == AiServiceMode.Official && !_officialAcknowledged;
    private bool _isResettingConversation;
    private int _conversationGeneration;
    private long _draftRevision;
    private long _turnRevision;
    private Func<object> _loginIdentity = null!;
    private int _quotaGeneration;
    private bool _isPreparingSkills;
    private EventHandler<LauncherAiSettings>? _settingsChangedHandler;
    private AiServiceMode _conversationMode = LauncherAiSettings.Defaults.Mode;
    private TaskCompletionSource? _activeTurnCompletion;
    private AiRecoveryStore? _activeTurnRecovery;


    internal event EventHandler? Opened;
    internal event EventHandler<bool>? BusyChanged;
    internal event EventHandler? FollowUpAttentionChanged;
    internal event EventHandler<string>? BackgroundReplyReady;
    internal event EventHandler? ConversationReset;
    internal event EventHandler? Dismissed;
    internal event EventHandler? OpenAiSettingsRequested;
    internal event EventHandler? OpenAccountSettingsRequested;
    internal event EventHandler? OpenConnectionSettingsRequested;
    internal event EventHandler? RestartLauncherRequested;
    internal event EventHandler<string>? SoundRequested;

    private string? _lastFailedPrompt;
    private Button? _localUndoButton;
    private Storyboard? _scrollButtonFade;

    internal bool IsOpen => _isOpen;
    internal bool IsBusy { get; private set; }
    internal bool LastReplySucceeded { get; private set; }
    internal bool HasPendingFollowUp { get; private set; }
    internal Guid? PendingFollowUpConversationId { get; private set; }
    private bool _scrollOnOpen;

    /// <summary>
    /// Marks that a previously submitted Issue has a new, safe follow-up ready for
    /// the original conversation. The synchronizer calls this after deduplication.
    /// </summary>
    internal void SetFollowUpAttention(bool pending, Guid? conversationId = null)
    {
        Guid? nextConversation = pending ? conversationId : null;
        if (HasPendingFollowUp == pending && PendingFollowUpConversationId == nextConversation) return;
        HasPendingFollowUp = pending;
        PendingFollowUpConversationId = nextConversation;
        if (IsConversationSessionsOpen)
            BuildSessionList(nextConversation);
        FollowUpAttentionChanged?.Invoke(this, EventArgs.Empty);
    }

    private ManagedSettings _managed = null!;
    private WindowSettings _windowSettings = null!;
    private Engine.LauncherJobManager _jobManager = null!;
    private Engine.LauncherPortOperation _deployment = null!;

    internal void AttachServices(WindowSettings settings, ManagedSettings managed, Engine.LauncherJobManager jobs, Engine.LauncherPortOperation deployment,
        RepositoryAccess repositories, GameDirectoryAccess game, Func<PortWatchSnapshot?> ranking, AiProtocolClient.RenewSession renew,
        Func<object> loginIdentity)
    {
        _loginIdentity = loginIdentity;
        _managed = managed;
        _tools = new(new Engine.SaveAccess(deployment, settings.Read), jobs, repositories.Catalog, game.GameReady, managed);
        _orchestrator = new(_tools, (name, args, token) => AiV2Actions.ExecuteAsync(name, args,
            input => AiKeyBindings.Read(input, settings.Current, repositories.Current), ranking, token))
        {
            Renew = renew,
            FileApproval = RequestFileApprovalAsync
        };
        _windowSettings = settings;
        _jobManager = jobs;
        _deployment = deployment;
    }

    public AiChatDrawerPane()
    {
        InitializeComponent();
        IntroMask.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            EndDrawerIntro();
        };
        InputBox.TextChanging += (_, _) => ++_draftRevision;
        InputBox.TextChanged += (_, _) =>
            InputHint.Visibility = InputBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        InputBox.TextCompositionStarted += (_, _) => _inputImeComposing = true;
        InputBox.TextCompositionEnded += (_, _) =>
        {
            _inputImeComposing = false;
            _inputImeLastEndTick = Environment.TickCount64;
        };
        InputBox.LostFocus += (_, _) => _inputImeComposing = false;
        InitializeConversationSessions(ConversationSessionsButton);
        InitializeComposerStatus();
        ChatScrollViewer.ViewChanged += (_, _) =>
        {
            if (!_isResettingConversation)
            {
                _transcriptFollow.ViewChanged(ChatScrollViewer.VerticalOffset, ChatScrollViewer.ScrollableHeight);
                if (_transcriptFollow.Following)
                {
                    SetScrollToBottomVisible(false);
                }
            }
        };
        SizeChanged += (_, _) => UpdateAdaptiveWidth();
        UpdateAdaptiveWidth();
        _activityTimer = DispatcherQueue.CreateTimer();
        _activityTimer.Interval = TimeSpan.FromMilliseconds(42);
        _activityTimer.Tick += (_, _) => AdvanceActivity();
        Loaded += (_, _) =>
        {
            SubscribeSettingsChanged();
            ApplySurfaceTint();
        };
        Unloaded += (_, _) =>
        {
            CancelAttachmentReview();
            CancelActiveTurn();
            _quotaRequest?.Cancel();
            ++_conversationGeneration;
            _transcriptFollow = new();
            ++_quotaGeneration;
            UnsubscribeSettingsChanged();
            _drawerSettled = false;
            EndDrawerIntro();
            CloseSessionControls();
            CompleteStatusTransition();
            StopActivity();
            ++_animationGeneration;
            _activeStoryboard?.Stop();
            _activeStoryboard = null;
            _scrollButtonFade?.Stop();
            _scrollButtonFade = null;
        };
    }

    private void SubscribeSettingsChanged()
    {
        _settingsChangedHandler ??= OnAiSettingsChanged;
        LauncherAiSettingsStore.SettingsChanged -= _settingsChangedHandler;
        LauncherAiSettingsStore.SettingsChanged += _settingsChangedHandler;
    }

    private void UnsubscribeSettingsChanged()
    {
        if (_settingsChangedHandler is not null)
            LauncherAiSettingsStore.SettingsChanged -= _settingsChangedHandler;
    }

    private void OnAiSettingsChanged(object? sender, LauncherAiSettings updated)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded) return;
            bool conversationScopeChanged = ConversationScopeChanged(updated) || _conversationMode != updated.Mode;
            if (_settings.FileAccessMode != updated.FileAccessMode ||
                (AiManagedAction.ExtraAllowed(_settings) && !AiManagedAction.ExtraAllowed(updated)) ||
                (_settings.AllowLauncherTools && !updated.AllowLauncherTools) ||
                (_settings.AllowWebsiteMcp && !updated.AllowWebsiteMcp))
                CancelActiveTurn();
            bool modeChanged = _settings.Mode != updated.Mode;
            _settings = updated;
            if (modeChanged)
            {
                ++_quotaGeneration;
                _lastQuota = null;
                ResetModeration();
                if (!NeedsAcknowledgement) _ = RefreshComposerMemeCatalogAsync();
                if (_isOpen && !_isClosing && updated.Mode == AiServiceMode.Official)
                    _ = RefreshHeaderQuotaAsync();
            }
            UpdateHeaderBadges();
            if (conversationScopeChanged) _ = ResetConversationAsync();
        });
    }

    internal void BindProtocolDispatch(Action<LauncherProtocolRequest> dispatch)
    {
        _orchestrator.LocalProtocolDispatch = req => DispatcherQueue.TryEnqueue(() => dispatch(req));
        BindManagedActions();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text.Get;
        _activityLanguage = text.Language;
        RefreshConversationSessionsLocalization();
        string T(string key, string fallback)
        {
            string v = _text(key);
            return string.IsNullOrEmpty(v) || string.Equals(v, key, StringComparison.Ordinal) ? fallback : v;
        }

        DrawerTitle.Text = T("aiAssistantButton", "AI 助手");
        WelcomeTitleText.Text = T("aiWelcomePrompt", "需要我帮你做什么？");
        WelcomeSubtitleText.Text = T("aiDrawerWelcomeSubtitle", "可直接诊断启动报错、检查着色器缓存、调整启动器设置或查询官网公开资料。");
        QuickPrompt1.Content = T("aiQuickPromptDiagnose", "诊断启动报错/掉帧");
        QuickPrompt2.Content = T("aiQuickPromptSettings", "查看当前启动器配置");
        QuickPrompt3.Content = T("aiQuickPromptShaders", "检查着色器缓存");
        QuickPrompt4.Content = T("aiQuickPromptDirs", "打开目录设置页");
        InputHint.Text = T("aiInputShort", "输入问题…");
        string inputHelp = T("aiDrawerInputPlaceholder", "输入问题…（Enter 发送，Shift+Enter 换行）");
        ToolTipService.SetToolTip(InputBox, inputHelp);
        AutomationProperties.SetHelpText(InputBox, inputHelp);
        ToolTipService.SetToolTip(NewChatButton, T("aiDrawerNewChat", "新建会话"));
        ToolTipService.SetToolTip(OpenSettingsButton, T("aiDrawerSettings", "AI 设置"));
        ToolTipService.SetToolTip(CloseButton, T("close", "关闭"));
        AutomationProperties.SetName(NewChatButton, T("aiDrawerNewChat", "新建会话"));
        AutomationProperties.SetName(OpenSettingsButton, T("aiDrawerSettings", "AI 设置"));
        AutomationProperties.SetName(CloseButton, T("close", "关闭"));
        ToolTipService.SetToolTip(ModerationCloseButton, T("close", "关闭"));
        AutomationProperties.SetName(ModerationCloseButton, T("close", "关闭"));
        AutomationProperties.SetName(InputBox, T("aiInput", "向 AI 助手提问"));
        UpdateAttachmentButton();
        AutomationProperties.SetName(SendOrStopButton, T("aiSend", "发送"));
        PendingErrorInfoBar.Title = T("aiPendingTitle", "有一条报错待诊断");
        ResumeErrorDiagnoseButton.Content = T("aiResume", "继续诊断报错");
        ModerationConnectionButton.Content = T("aiOpenConnectionSettings", "前往连接设置");
        ModerationSwitchCustomButton.Content = T("aiSwitchToCustom", "切换为自定义 API");
        AutomationProperties.SetName(ModerationConnectionButton, T("aiOpenConnectionSettings", "前往连接设置"));
        AutomationProperties.SetName(ModerationSwitchCustomButton, T("aiSwitchToCustom", "切换为自定义 API"));
        ScrollToBottomText.Text = T("aiScrollToBottom", "回到底部");
        AutomationProperties.SetName(ScrollToBottomButton, ScrollToBottomText.Text);
        SynchronizeOfficialDisclosure();
        UpdateHeaderBadges();
    }

    private string T(string key, string fallback)
    {
        string value = _text(key);
        return string.IsNullOrEmpty(value) || string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    internal void ApplyPalette(
        Brush surface, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, Brush accentSoft, Brush accentText,
        bool isDark, bool highContrast, Brush? accentStrong = null, Brush? onAccentSoft = null)
    {
        CompleteStatusTransition();
        _highContrast = highContrast;
        if (highContrast)
        {
            EndDrawerIntro();
            if (_sessionsAnimation != null) FinishSessions();
        }
        _dialogTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;
        if (_visibleAiDialog is not null) _visibleAiDialog.RequestedTheme = _dialogTheme;
        SetBrush("AiSurfaceBrush", surface);
        SetBrush("AiCardBrush", surface);
        SetBrush("AiCommandBrush", highContrast ? surface : new SolidColorBrush(LauncherControlFill.Rest(isDark)));
        if (!highContrast && surface is SolidColorBrush card)
        {
            var c = card.Color;
            int lift = isDark ? 10 : 7;
            ((SolidColorBrush)Resources["AiCardBrush"]).Color = Color.FromArgb(255,
                (byte)Math.Min(c.R + lift, 255), (byte)Math.Min(c.G + lift, 255), (byte)Math.Min(c.B + lift, 255));
        }
        SetBrush("AiLineBrush", line);
        SetBrush("AiTitleBrush", title);
        SetBrush("AiTextBrush", text);
        SetBrush("AiMutedBrush", muted);
        SetBrush("AiAccentBrush", accent);
        SetBrush("AiAccentStrongBrush", accentStrong ?? accent);
        SetBrush("AiAccentSoftBrush", accentSoft);
        SetBrush("AiOnAccentSoftBrush", onAccentSoft ?? accent);
        SetBrush("AiAccentTextBrush", accentText);

        Color surfaceColor = surface is SolidColorBrush sb ? sb.Color : (isDark ? Color.FromArgb(255, 24, 20, 30) : Color.FromArgb(255, 252, 248, 251));
        IntroSurface.Color = Color.FromArgb(255, surfaceColor.R, surfaceColor.G, surfaceColor.B);
        var glow = ((SolidColorBrush)Resources["AiAccentStrongBrush"]).Color;
        IntroGlow.Color = Color.FromArgb(34, glow.R, glow.G, glow.B);
        IntroEdge.Color = Color.FromArgb(0, glow.R, glow.G, glow.B);
        PaneAcrylic.TintColor = surfaceColor;
        PaneAcrylic.TintOpacity = highContrast ? 1.0 : (isDark ? 0.86 : 0.84);
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1.0 : (isDark ? 0.90 : 0.94);
        PaneAcrylic.FallbackColor = surfaceColor;
        var quotaBrush = (AcrylicBrush)Resources["AiQuotaAcrylic"];
        quotaBrush.TintColor = quotaBrush.FallbackColor = IntroSurface.Color;
        quotaBrush.TintLuminosityOpacity = PaneAcrylic.TintLuminosityOpacity;
        ApplySurfaceTint();
    }

    internal void SetMotionEffects(AppearanceMotionEffects effects)
    {
        if (_motionEffects != effects) CompleteStatusTransition();
        _motionEffects = effects;
        ApplySurfaceTint();
    }

    internal void SetReduceMotion(bool reduceMotion)
    {
        if (_reduceMotion == reduceMotion) return;
        _reduceMotion = reduceMotion;
        if (reduceMotion)
        {
            EndDrawerIntro();
            if (_sessionsAnimation != null) FinishSessions();
            CompleteStatusTransition();
        }
        if (!_activityActive) return;
        if (reduceMotion)
        {
            AnimateActivityRow(show: true);
            ActivityDetail.Foreground = (Brush)Resources["AiMutedBrush"];
        }
        UpdateActivityMotion();
    }

    internal void ApplyCornerStyle(bool rounded)
    {
        LauncherCornerStyle.Apply(PaneSurface, Border.CornerRadiusProperty, new CornerRadius(14), rounded);
        IntroMask.CornerRadius = rounded ? new CornerRadius(13) : new CornerRadius(0);
        SessionRail.CornerRadius = rounded ? new CornerRadius(13, 0, 0, 13) : new CornerRadius(0);
        var ctrl = new CornerRadius(rounded ? 8 : 0);
        ComposerQuotaButton.CornerRadius = ctrl;
        AcceptNoticeButton.CornerRadius = ctrl;
        ModerationStrip.CornerRadius = ctrl;
        ModerationConnectionButton.CornerRadius = rounded ? new CornerRadius(6) : new CornerRadius(0);
        ModerationSwitchCustomButton.CornerRadius = rounded ? new CornerRadius(6) : new CornerRadius(0);
        ScrollToBottomButton.CornerRadius = rounded ? new CornerRadius(16) : new CornerRadius(0);
        ComposerBar.CornerRadius = rounded ? new CornerRadius(10) : new CornerRadius(0);
        InputBox.CornerRadius = ctrl;
        AttachButton.CornerRadius = MemeButton.CornerRadius = SendOrStopButton.CornerRadius = ctrl;
        foreach (var chip in new[] { QuickPrompt1, QuickPrompt2, QuickPrompt3, QuickPrompt4 })
            chip.CornerRadius = ctrl;
    }

    internal void Open(Control returnFocus, bool reduceMotion, bool fromEntry = true)
    {
        _returnFocus = returnFocus;
        SetReduceMotion(reduceMotion || !new UISettings().AnimationsEnabled);
        _settings = LauncherAiSettingsStore.Load();
        UpdateHeaderBadges();
        if (!NeedsAcknowledgement) _ = RefreshComposerMemeCatalogAsync();

        if (_isOpen && !_isClosing)
        {
            (NeedsAcknowledgement ? (Control)AcceptNoticeButton : InputBox).Focus(FocusState.Programmatic);
            return;
        }

        _isOpen = true;
        _isClosing = false;
        _drawerSettled = false;
        _preferSessions = !_windowSettings.Current.Ui.AiSessionsCollapsed;
        UpdateComposerStatus();
        Visibility = Visibility.Visible;
        UpdateActivityMotion();
        ApplySurfaceTint();
        if (_activeConversationScope != ConversationScope(_settings))
            _ = ResetConversationAsync();
        else if (IsBusy || _scrollOnOpen)
            ScrollToBottom();
        _scrollOnOpen = false;
        UpdateAdaptiveWidth();
        if (fromEntry) PrepareDrawerIntro();
        AnimateDrawer(show: true);
        Opened?.Invoke(this, EventArgs.Empty);
        DeferFocus(NeedsAcknowledgement ? AcceptNoticeButton : InputBox);
        if (HasPendingFollowUp)
            _ = ShowPendingIssueFollowUpAsync();
        if (_settings.Mode == AiServiceMode.Official && !NeedsAcknowledgement)
            _ = RefreshHeaderQuotaAsync();
        UpdatePendingErrorBanner();
    }

    internal async Task OpenWithErrorContextAsync(AiErrorContext context, Control returnFocus, bool reduceMotion,
        bool resume = false)
    {
        EndDrawerIntro();
        Open(returnFocus, reduceMotion, fromEntry: false);
        _settings = LauncherAiSettingsStore.Load();
        UpdateHeaderBadges();

        bool ready;
        if (_settings.Mode == AiServiceMode.Custom)
        {
            ready = !string.IsNullOrWhiteSpace(_settings.CustomBaseUrl) && !string.IsNullOrWhiteSpace(_settings.CustomModel);
        }
        else
        {
            ready = !OfficialPaused && AiOfficialAccessPolicy.CanSendOfficialRequest(LauncherAuth.IsSignedIn, _lastQuota);
        }

        if (NeedsAcknowledgement || !ready)
        {
            _pendingErrorContext = context;
            UpdatePendingErrorBanner();
            if (OfficialPaused) return;
            if (_settings.Mode == AiServiceMode.Official && AiOfficialAccessPolicy.IsOfficialModelLocked(LauncherAuth.IsSignedIn))
                ShowErrorInfoBar("auth_required", T("aiQuotaLoginRequired", "请先登录启动器账号解锁官方模型，或切换自定义 API 后点击下方「继续诊断刚才的报错」。"), null);
            else if (_settings.Mode == AiServiceMode.Custom)
                ShowErrorInfoBar("missing_model", T("aiSetupRequired", "请先配置自定义 API，再继续诊断。"), null);
            return;
        }

        _pendingErrorContext = context;
        if (!AiComposerSubmission.CanDiagnose(resume,
            _isStreaming || _isPreparingSkills || _isResettingConversation || _importing || _attachmentMenuOpen,
            InputBox.Text.Length != 0, _pendingAttachments.Count != 0, MessagesPanel.Children.Count != 0,
            _localConversationSaved && _conversationStorageNotice is null))
        {
            UpdatePendingErrorBanner();
            if (resume)
                PendingErrorInfoBar.Message += Environment.NewLine + T("aiDiagnosticDeferred",
                    "请先结束当前操作并处理附件。若有未保存的对话，请先新建会话，再继续诊断。");
            return;
        }

        UpdatePendingErrorBanner();
        int drawer = _animationGeneration;
        int nextConversation = _conversationGeneration + 1;
        await ResetConversationAsync().ConfigureAwait(true);
        if (drawer != _animationGeneration || nextConversation != _conversationGeneration ||
            !ReferenceEquals(_pendingErrorContext, context) || !_isOpen || _isClosing ||
            ConversationScopeChanged(LauncherAiSettingsStore.Load())) return;
        await SendCurrentInputAsync(context).ConfigureAwait(true);
    }

    private void UpdatePendingErrorBanner()
    {
        if (_pendingErrorContext is { } ctx)
        {
            PendingErrorInfoBar.Message = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                T("aiDrawerAuditLabel", "报错：{0}"), AiErrorContextFormatter.SanitizeText(ctx.Title, 80));
            PendingErrorInfoBar.IsOpen = true;
        }
        else
        {
            PendingErrorInfoBar.IsOpen = false;
        }
    }

    private void ResumeErrorDiagnoseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingErrorContext is { } ctx)
            _ = OpenWithErrorContextAsync(ctx, _returnFocus ?? this, _reduceMotion, resume: true);
    }

    internal void Toggle(Control returnFocus, bool reduceMotion)
    {
        if (_isOpen && !_isClosing)
            Dismiss();
        else
            Open(returnFocus, reduceMotion);
    }

    internal void NotifyAccountStateChanged(long? uid)
    {
        _settings = LauncherAiSettingsStore.Load();
        if (LauncherOnlineStatus.AccountsDisabled)
        {
            if (_settings.Mode == AiServiceMode.Official) CancelActiveTurn();
            ++_quotaGeneration;
            _quotaRequest?.Cancel();
        }
        if (_officialConversationUid != uid)
        {
            _officialAcknowledged = NoticeStore.HasAccepted(uid);
            _officialConversationUid = uid;
            ++_quotaGeneration;
            _lastQuota = null;
            ResetModeration();
            if (_settings.Mode == AiServiceMode.Official)
            {
                InputBox.Text = string.Empty;
                _pendingErrorContext = null;
                UpdatePendingErrorBanner();
            }
        }
        if (ConversationScopeChanged(_settings))
            _ = ResetConversationAsync();
        UpdateHeaderBadges();
        if (_isOpen && !_isClosing && _settings.Mode == AiServiceMode.Official)
            _ = RefreshHeaderQuotaAsync();
    }

    internal void Dismiss()
    {
        if (!_isOpen || _isClosing)
            return;
        _isClosing = true;
        _drawerSettled = false;
        EndDrawerIntro();
        CompleteStatusTransition();
        UpdateActivityMotion();
        // Dismissing the drawer withdraws installation consent, not the conversation.
        _extraInstallCancellation?.Cancel();
        CancelPendingFileApproval();
        CancelAttachmentReview();
        CloseSessionDialogs();
        if (_sessionsAnimation != null) FinishSessions();
        AnimateDrawer(show: false);
    }

    private void UpdateAdaptiveWidth()
    {
        double avail = ActualWidth;
        _paneWidth = avail > 0 ? Math.Min(Math.Max(0, avail - 28), Math.Clamp(avail * 0.395, 386, 448)) : DefaultPaneWidth;
        ChatColumn.Width = new GridLength(Math.Max(0, _paneWidth - 2));
        LayoutSessions();
    }

    private Brush? _readingSurface;
    internal void SetReadingSurface(Brush? surface)
    {
        _readingSurface = surface;
        ApplySurfaceTint();
    }

    private void ApplySurfaceTint()
    {
        bool integrated = _readingSurface is not null && !_highContrast && _motionEffects == AppearanceMotionEffects.Full;
        bool useAcrylic = !integrated && !_highContrast && _motionEffects == AppearanceMotionEffects.Full;
        ((AcrylicBrush)Resources["AiQuotaAcrylic"]).AlwaysUseFallback = !useAcrylic;
        if (ComposerQuotaButton.Flyout is Flyout quotaFlyout)
            quotaFlyout.AreOpenCloseAnimationsEnabled = useAcrylic && !_reduceMotion;
        if (integrated)
        {
            PaneSurface.Background = _readingSurface;
            return;
        }
        // A stable opaque backing avoids sampling the busy page under the drawer.
        _paneSpeedTint ??= new SolidColorBrush();
        _paneSpeedTint.Color = LauncherPalette.OpaqueSpeedTint(PaneAcrylic);
        if (!ReferenceEquals(PaneSurface.Background, _paneSpeedTint))
            PaneSurface.Background = _paneSpeedTint;
    }

    private void PrepareDrawerIntro()
    {
        if (_introSeen) return;
        if (_reduceMotion || _highContrast || IsBusy) return;
        _introSeen = true;
        // Start the vector stars only after the drawer has reached its final position.
        IntroMask.Opacity = 1;
        IntroMask.Visibility = Visibility.Visible;
    }

    private void PlayDrawerIntro()
    {
        if (IntroMask.Visibility != Visibility.Visible) return;
        // Layout the Viewbox at full size and let Loaded/RefreshCycle run
        // before starting the star's storyboard on the next rendered frame.
        IntroStar.Opacity = 0;
        IntroStar.Visibility = Visibility.Visible;
        IntroMask.UpdateLayout();
        CompositionTarget.Rendering += BeginIntroOnFrame;
    }

    private void BeginIntroOnFrame(object? sender, object args)
    {
        CompositionTarget.Rendering -= BeginIntroOnFrame;
        if (!IsLoaded || IntroMask.Visibility != Visibility.Visible) return;
        if (_reduceMotion || _highContrast || IsBusy || _isClosing)
        {
            EndDrawerIntro();
            return;
        }

        bool fast = _motionEffects == AppearanceMotionEffects.Speed;
        var intro = new Storyboard();
        IntroStar.Opacity = 1;
        IntroStar.AddIntro(intro, (SolidColorBrush)Resources["AiAccentStrongBrush"], fast);
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new DiscreteDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(fast ? 675 : 1235), Value = 1
        });
        fade.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(fast ? 880 : 1535), Value = 0,
            KeySpline = new KeySpline
            {
                ControlPoint1 = new Windows.Foundation.Point(.32, 0),
                ControlPoint2 = new Windows.Foundation.Point(.2, 1)
            }
        });
        Storyboard.SetTarget(fade, IntroMask);
        Storyboard.SetTargetProperty(fade, "Opacity");
        intro.Children.Add(fade);
        intro.Completed += (_, _) =>
        {
            if (_introStoryboard == intro) EndDrawerIntro();
        };
        _introStoryboard = intro;
        intro.Begin();
    }

    private void EndDrawerIntro()
    {
        CompositionTarget.Rendering -= BeginIntroOnFrame;
        if (IntroMask.Visibility == Visibility.Collapsed) return;
        IntroMask.Visibility = Visibility.Collapsed;
        IntroStar.Visibility = Visibility.Collapsed;
        var intro = _introStoryboard;
        _introStoryboard = null;
        intro?.Stop();
        TryExpandSessions();
    }

    private void AnimateDrawer(bool show)
    {
        int gen = ++_animationGeneration;
        // Capture the presented pose before stopping, so rapid toggles can reverse in place.
        bool reversing = _activeStoryboard is not null;
        double scale = PaneTransform.ScaleX, x = PaneTransform.TranslateX, y = PaneTransform.TranslateY;
        double opacity = OverlayRoot.Opacity;
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        if (_reduceMotion)
        {
            FinishDrawerAnimation(show, gen);
            return;
        }

        // 标题栏在 ScaledViewport 外，面板完成布局后才能把按钮中心换算到浮层坐标。
        UpdateLayout();
        double width = PaneSurface.ActualWidth, height = PaneSurface.ActualHeight;
        var margin = PaneSurface.Margin;
        double cx = OverlayRoot.ActualWidth - margin.Right - width / 2;
        double cy = margin.Top + height / 2;
        var origin = new Windows.Foundation.Point(cx, margin.Top);
        if (_returnFocus is { IsLoaded: true, Visibility: Visibility.Visible, ActualWidth: > 0 } entry
            && entry != this && entry.XamlRoot == XamlRoot)
        {
            origin = entry.TransformToVisual(OverlayRoot).TransformPoint(
                new Windows.Foundation.Point(entry.ActualWidth / 2, entry.ActualHeight / 2));
        }
        double dx = origin.X - cx, dy = origin.Y - cy;
        double small = Math.Clamp(32 / Math.Max(1, Math.Max(width, height)), .035, .12);
        if (!reversing && show) (scale, x, y, opacity) = (small, dx, dy, 0);
        var sb = new Storyboard();
        int duration = show ? 320 : 230;
        void Tween(DependencyObject target, string property, double start, double end, int ms)
        {
            var animation = new DoubleAnimationUsingKeyFrames();
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = start });
            animation.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(ms), Value = end,
                KeySpline = new KeySpline
                {
                    ControlPoint1 = show ? new Windows.Foundation.Point(.18, .82) : new Windows.Foundation.Point(.4, 0),
                    ControlPoint2 = show ? new Windows.Foundation.Point(.25, 1) : new Windows.Foundation.Point(.78, .3)
                }
            });
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            sb.Children.Add(animation);
        }
        Tween(PaneTransform, "ScaleX", scale, show ? 1 : small, duration);
        Tween(PaneTransform, "ScaleY", scale, show ? 1 : small, duration);
        Tween(PaneTransform, "TranslateX", x, show ? 0 : dx, duration);
        Tween(PaneTransform, "TranslateY", y, show ? 0 : dy, duration);
        Tween(OverlayRoot, "Opacity", opacity, show ? 1 : 0, show ? 175 : duration);
        sb.Completed += (_, _) => FinishDrawerAnimation(show, gen);
        _activeStoryboard = sb;
        sb.Begin();
    }

    private void FinishDrawerAnimation(bool show, int gen)
    {
        if (gen != _animationGeneration) return;
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        OverlayRoot.Opacity = show ? 1 : 0;
        PaneTransform.ScaleX = PaneTransform.ScaleY = 1;
        PaneTransform.TranslateX = PaneTransform.TranslateY = 0;
        _drawerSettled = show;
        if (show) PlayDrawerIntro();
        if (show) TryExpandSessions();
        else
        {
            CloseSessionControls();
            _isOpen = false;
            _quotaTimer?.Stop();
            CancelReasoningLookup();
            _isClosing = false;
            Visibility = Visibility.Collapsed;
            Dismissed?.Invoke(this, EventArgs.Empty);
            if (_restoreFocusOnDismiss)
                _returnFocus?.Focus(FocusState.Programmatic);
            _restoreFocusOnDismiss = true;
        }
    }

    private async Task RefreshHeaderQuotaAsync(bool preserveError = false)
    {
        if (NeedsAcknowledgement || OfficialPaused || _settings.Mode != AiServiceMode.Official) return;
        var login = _loginIdentity();
        int generation = ++_quotaGeneration;
        _quotaRequest?.Cancel();
        using var cts = _quotaRequest = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var q = await AiProtocolClient.GetOfficialQuotaAsync(cts.Token, _orchestrator.Renew).ConfigureAwait(true);
            if (generation != _quotaGeneration || cts.IsCancellationRequested || OfficialPaused ||
                _settings.Mode != AiServiceMode.Official || !ReferenceEquals(login, _loginIdentity())) return;
            _lastQuota = q;
            UpdateHeaderBadges();
            if (string.Equals(q.ErrorCode, "auth_required", StringComparison.Ordinal))
                ShowErrorInfoBar("auth_required", T("aiQuotaLoginRequired", "请先登录启动器账号以使用官方 AI（哦鲸鲸），或切换为自定义 API。"), q);
            else if (!preserveError && _statusActionKind != "attachment")
                InlineStatusInfoBar.IsOpen = false;
        }
        catch
        {
            // Non-fatal background refresh.
        }
        finally
        {
            if (ReferenceEquals(_quotaRequest, cts)) _quotaRequest = null;
        }
    }

    private void UpdateHeaderBadges()
    {
        string quotaHint = string.Empty;
        ToolsBadgeText.Text = string.Empty;
        ToolTipService.SetToolTip(ModeBadgeText, null);
        FullAccessBadge.Visibility = _settings.AllowLauncherTools && _settings.FileAccessMode == LauncherVI.Mcp.McpFileAccessMode.FullAccess
            ? Visibility.Visible : Visibility.Collapsed;
        var accessWarning = T("aiFileFull", "完全放行");
        ToolTipService.SetToolTip(FullAccessBadge, accessWarning);
        AutomationProperties.SetName(FullAccessBadge, accessWarning);
        SynchronizeOfficialDisclosure();
        UpdateAttachmentButton();
        UpdateComposerStatus();
        UpdateTurnActions();
        bool paused = OfficialPaused;
        QuickPrompt1.IsEnabled = QuickPrompt2.IsEnabled = QuickPrompt3.IsEnabled = QuickPrompt4.IsEnabled =
            ResumeErrorDiagnoseButton.IsEnabled = !paused;
        ModerationActionsRow.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        UpdateLocalUndoButtonState();
        if (paused)
        {
            InputBox.IsEnabled = SendOrStopButton.IsEnabled = false;
            ModeBadgeText.Text = T("aiPaused", "已暂停");
            ToolTipService.SetToolTip(ModeBadgeText, IpDisabledHint);
            if (_statusActionKind == "account") InlineStatusInfoBar.IsOpen = false;
            UpdateModerationStrip(IpDisabledHint);
            return;
        }
        if (_settings.Mode == AiServiceMode.Official)
        {
            bool locked = AiOfficialAccessPolicy.IsOfficialModelLocked(LauncherAuth.IsSignedIn);
            string persona = _lastQuota?.PersonaName is { Length: > 0 } p ? p : T("aiPersonaDefault", "哦鲸鲸");
            if (locked)
            {
                SetModerationStrip(null);
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaLockedBadge", "🔒 {0} · 官方 AI（登录后解锁）"), persona);
                quotaHint = T("aiQuotaLoginRequired", "请先登录启动器账号解锁官方模型，或切换自定义 API");
                InputBox.IsEnabled = false;
                SendOrStopButton.IsEnabled = false;
                return;
            }

            var restriction = AiModerationNotice.Restriction(_lastQuota, T);
            UpdateModerationStrip(restriction);
            bool blockedByModeration = restriction is not null;
            InputBox.IsEnabled = !blockedByModeration;
            SendOrStopButton.IsEnabled = !blockedByModeration && !_importing && !_isPreparingSkills;
            if (restriction is not null)
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    _lastQuota?.Silenced == true ? T("aiQuotaSilencedBadge", "{0} · 禁言中")
                        : T("aiQuotaPausedBadge", "{0} · 官方 AI（已暂停）"), persona);
                quotaHint = restriction;
            }
            else if (_lastQuota is { Ok: true, IsUnlimited: true })
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, T("aiQuotaPersonaBadge", "{0} · {1}"), persona, GetUnlimitedBadge(_lastQuota));
                quotaHint = _lastQuota.FormatSummary(T);
            }
            else if (_lastQuota is { HasQuotaDetails: true })
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaOfficialBadge", "{0} · 官方 AI"), persona);
                quotaHint = _lastQuota.FormatSummary(T);
            }
            else
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaOfficialBadge", "{0} · 官方 AI"), persona);
            }
        }
        else
        {
            SetModerationStrip(null);
            InputBox.IsEnabled = true;
            SendOrStopButton.IsEnabled = !_importing && !_isPreparingSkills;
            string model = string.IsNullOrWhiteSpace(_settings.CustomModel) ? T("aiQuotaNoModelText", "未配置模型") : _settings.CustomModel;
            ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                T("aiQuotaCustomBadge", "自定义 AI · {0}"), model);
            quotaHint = $"{_settings.CustomProtocol} · {T("aiQuotaCustomUnlimited", "BYOK 无官方限额")}";
        }

        if (_settings.Mode == AiServiceMode.Custom || _lastQuota is { Ok: true, Silenced: false, Banned: false })
        {
            string model = _settings.Mode == AiServiceMode.Custom ? _settings.CustomModel
                : !string.IsNullOrWhiteSpace(_lastQuota?.ModelLabel) ? _lastQuota.ModelLabel : _lastQuota?.Model ?? "";
            if (!string.IsNullOrWhiteSpace(model))
            {
                var tools = _settings.AllowLauncherTools ? T("aiToolsOn", "工具开") : T("aiToolsOff", "工具关");
                ModeBadgeText.Text = model;
                ToolsBadgeText.Text = " · " + tools;
            }
        }
        ToolTipService.SetToolTip(ModeBadgeText, ModeBadgeText.Text + ToolsBadgeText.Text
            + (quotaHint.Length == 0 ? "" : "\n" + quotaHint));
    }

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (!_isOpen || _isClosing) return;
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isOpen || _isClosing) return;
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    private void OpenSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _restoreFocusOnDismiss = false;
        Dismiss();
        OpenAiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ModerationConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        _restoreFocusOnDismiss = false;
        Dismiss();
        if (OpenConnectionSettingsRequested is not null)
            OpenConnectionSettingsRequested.Invoke(this, EventArgs.Empty);
        else
            _orchestrator.LocalProtocolDispatch?.Invoke(new LauncherProtocolRequest(LauncherProtocolActivation.OpenPage, Target: "settings/connection"));
    }

    private void ModerationSwitchCustomButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "selected");
        var updated = LauncherAiSettingsStore.Save(_settings with { Mode = AiServiceMode.Custom });
        _settings = updated;
        UpdateHeaderBadges();
        bool configured = !string.IsNullOrWhiteSpace(updated.CustomBaseUrl) && !string.IsNullOrWhiteSpace(updated.CustomModel);
        if (!configured)
        {
            _restoreFocusOnDismiss = false;
            Dismiss();
            OpenAiSettingsRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void InlineStatusActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_statusActionKind == "retry")
        {
            string? retryPrompt = _lastFailedPrompt;
            InlineStatusInfoBar.IsOpen = false;
            if (!string.IsNullOrWhiteSpace(retryPrompt) && !_isStreaming && InputBox.IsEnabled)
            {
                InputBox.Text = retryPrompt;
                InputBox.SelectionStart = InputBox.Text.Length;
                _ = SendCurrentInputAsync();
            }
            return;
        }
        if (_statusActionKind == "restart")
        {
            SoundRequested?.Invoke(this, "selected");
            RestartLauncherRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        _restoreFocusOnDismiss = false;
        Dismiss();
        if (_statusActionKind == "connection")
        {
            if (OpenConnectionSettingsRequested is not null)
                OpenConnectionSettingsRequested.Invoke(this, EventArgs.Empty);
            else
                _orchestrator.LocalProtocolDispatch?.Invoke(new LauncherProtocolRequest(LauncherProtocolActivation.OpenPage, Target: "settings/connection"));
        }
        else if (_statusActionKind == "account")
            OpenAccountSettingsRequested?.Invoke(this, EventArgs.Empty);
        else
            OpenAiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void NewChatButton_Click(object sender, RoutedEventArgs e)
    {
        ReturnToChat();
        await ResetConversationAsync().ConfigureAwait(true);
        DeferFocus(InputBox);
    }

    private async Task ResetConversationAsync(AiChatSession? session = null)
    {
        CancelAttachmentReview();
        // Account/provider changes may arrive while the old transcript is fading or replaying.
        // Hide it immediately and invalidate any in-flight media before returning to the reset.
        if (_activeConversationScope.Length != 0 && ConversationScopeChanged(_settings))
        {
            CloseSessionControls();
            MessagesPanel.Children.Clear();
            MessagesPanel.Visibility = Visibility.Collapsed;
            InputBox.Text = string.Empty;
            ClearComposerAttachments();
            if (_isResettingConversation) ++_conversationGeneration;
        }
        if (_isResettingConversation) return;
        _isResettingConversation = true;
        _transcriptFollow = new();
        _lastFailedPrompt = null;
        _localUndoButton = null;
        SetScrollToBottomVisible(false, immediate: true);
        _scrollOnOpen = false;
        ConversationReset?.Invoke(this, EventArgs.Empty);
        int resetGeneration = ++_conversationGeneration;
        NewChatButton.IsEnabled = false;
        try
        {
            CancelActiveTurn();
            _suppressActivityTerminal = true;
            StopActivity();
            // Let the canceled turn finish before clearing its mutable history.
            if (_activeTurnCompletion is { } completion)
                await completion.Task.ConfigureAwait(true);
            ClearComposerAttachments();
            _promptTokens = null;
            _outputSpeed = null;
            UpdateComposerStatus();
            await FadeAndClearMessagesAsync().ConfigureAwait(true);
            if (resetGeneration != _conversationGeneration) session = null;
            var restored = ActivateConversationSession(session);
            _conversationMode = _settings.Mode;
            InlineStatusInfoBar.IsOpen = false;
            ClearModerationWarning();
            SynchronizeOfficialDisclosure();
            if (restored.Count != 0)
            {
                AiOfficialMemeCatalog memes = await LoadMemeCatalogAsync(_conversationMode, CancellationToken.None);
                string? restoredPrompt = null;
                foreach (var message in restored)
                {
                    if (resetGeneration != _conversationGeneration) break;
                    if (message.Role == "user")
                    {
                        restoredPrompt = message.Content;
                        AppendUserBubble(message.Content);
                    }
                    else
                    {
                        var (reply, _, actions) = AppendAssistantBubblePlaceholder();
                        var memeReply = memes.ParseAssistantReply(_conversationMode, message.Content);
                        RenderAnswer(reply, CleanAssistantTextAndRenderActions(memeReply.Text, actions, restoredPrompt));
                        await RenderOfficialMemesAsync(memeReply.Memes, actions, resetGeneration, CancellationToken.None);
                        if (actions.Children.Count > 0 && actions.Parent is StackPanel bubble) bubble.Visibility = Visibility.Visible;
                    }
                }
                if (resetGeneration != _conversationGeneration)
                {
                    MessagesPanel.Children.Clear();
                    restored = ActivateConversationSession(null);
                    _conversationMode = _settings.Mode;
                    SynchronizeOfficialDisclosure();
                }
            }
            MessagesPanel.Visibility = restored.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyStatePanel.Visibility = restored.Count != 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateTurnActions();
            ChatScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        }
        finally
        {
            _isResettingConversation = false;
            NewChatButton.IsEnabled = true;
            if (IsConversationSessionsOpen && !_isClosing) BuildSessionList();
            else TryExpandSessions();
        }
    }

    private void SynchronizeOfficialDisclosure()
    {
        bool blocked = NeedsAcknowledgement;
        bool wasBlocked = NoticePage.Visibility == Visibility.Visible;
        NoticeTitle.Text = T("aiNoticeTitle", "官方 AI 使用提醒");
        NoticeText.Text = OfficialPaused ? IpDisabledHint : T("aiOfficialConversationNotice", AiOfficialDisclosureCopy.ConversationNotice);
        AcceptNoticeButton.IsEnabled = !OfficialPaused;
        AcceptNoticeButton.Content = _officialConversationUid is > 0
            ? T("aiNoticeAccept", "我已知晓") : T("aiQuotaLoginAction", "登录账号");
        NoticePage.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        ChatAlerts.Visibility = ChatScrollViewer.Visibility = ChatFooter.Visibility =
            NewChatButton.Visibility = blocked ? Visibility.Collapsed : Visibility.Visible;
        ConversationSessionsButton.Visibility = blocked || IsConversationSessionsOpen ? Visibility.Collapsed : Visibility.Visible;
        if (blocked && !wasBlocked)
        {
            CloseSessionControls();
            if (_isOpen && !_isClosing) DeferFocus(AcceptNoticeButton);
        }
        else if (!blocked && wasBlocked) TryExpandSessions();
    }

    private void AcceptNoticeButton_Click(object sender, RoutedEventArgs e)
    {
        if (OfficialPaused || !NeedsAcknowledgement || !_isOpen || _isClosing) return;
        if (_officialConversationUid is not long uid || uid <= 0 || !LauncherAuth.IsSignedIn)
        {
            _restoreFocusOnDismiss = false;
            Dismiss();
            OpenAccountSettingsRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (!NoticeStore.TryAccept(uid))
            LauncherLog.Write("ai", "无法保存官方 AI 提醒确认记录，本次仅在当前登录期间有效。");
        _officialAcknowledged = true;
        UpdateHeaderBadges();
        _ = RefreshComposerMemeCatalogAsync();
        _ = RefreshHeaderQuotaAsync();
        DeferFocus(InputBox.IsEnabled ? InputBox : OpenSettingsButton);
    }

    internal void OpenGraphicsQuestion(string repo, string language, Control returnFocus, bool reduceMotion)
    {
        Open(returnFocus, reduceMotion, fromEntry: false);
        // Leave the question as a draft. Never replace an existing conversation draft or send automatically.
        if (OfficialPaused || IsBusy || !string.IsNullOrWhiteSpace(InputBox.Text) || _pendingAttachments.Count > 0) return;
        InputBox.Text = language switch
        {
            "en" => $"Which graphics settings would you recommend for {repo} on my PC, and why?",
            "ja" => $"この PC で {repo} を遊ぶときのおすすめの画質設定と理由を教えてください。",
            "zh-Hant" => $"我的電腦執行 {repo} 時，建議怎麼設定畫質？請說明原因。",
            _ => $"我的电脑运行 {repo} 时，建议怎么设置画质？请说明原因。"
        };
        InputBox.SelectionStart = InputBox.Text.Length;
    }

    private void QuickPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (OfficialPaused || _isPreparingSkills || _isStreaming || _isResettingConversation || _importing) return;
        if (sender is Button btn && btn.Content is string prompt && !string.IsNullOrWhiteSpace(prompt))
        {
            InputBox.Text = prompt;
            if (_pendingAttachments.Count == 0) _ = SendCurrentInputAsync();
            else InputBox.Focus(FocusState.Programmatic);
        }
    }

    private bool _inputImeComposing;
    private long _inputImeLastEndTick;

    private static bool IsImeCompositionKey(KeyRoutedEventArgs e, bool composing, long lastEndTick)
    {
        const VirtualKey processKey = (VirtualKey)229; // VK_PROCESSKEY
        if (composing || e.Key == processKey || e.OriginalKey == processKey)
            return true;
        if (lastEndTick != 0 && Environment.TickCount64 - lastEndTick < 50)
            return true;
        return IsImm32Composing();
    }

    private static bool IsImm32Composing()
    {
        static bool HasCompositionString(nint hwnd)
        {
            if (hwnd == 0) return false;
            nint hImc = ImmGetContext(hwnd);
            if (hImc == 0) return false;
            try
            {
                return ImmGetCompositionStringW(hImc, 0x0008 /* GCS_COMPSTR */, 0, 0) > 0;
            }
            finally
            {
                ImmReleaseContext(hwnd, hImc);
            }
        }
        try
        {
            nint focused = GetFocus();
            if (HasCompositionString(focused)) return true;
            nint main = App.MainWindowHandle();
            return main != focused && HasCompositionString(main);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetFocus();

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern nint ImmGetContext(nint hWnd);

    [System.Runtime.InteropServices.DllImport("imm32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int ImmGetCompositionStringW(nint hImc, uint dwIndex, nint lpBuf, uint dwBufLen);

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(nint hWnd, nint hImc);

    private void InputBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter && e.OriginalKey != (VirtualKey)229)
            return;
        if (IsImeCompositionKey(e, _inputImeComposing, _inputImeLastEndTick))
            return;
        if (e.Key != VirtualKey.Enter)
            return;
        bool shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (!shiftDown)
        {
            e.Handled = true;
            if (!_isStreaming)
                _ = SendCurrentInputAsync();
        }
    }

    private void SendOrStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming)
        {
            _stopRequested = true;
            CancelActiveTurn();
            return;
        }
        _ = SendCurrentInputAsync();
    }

    private void ApplyModeration(AiModerationEvent mod)
    {
        if (string.Equals(mod.Action, "silence", StringComparison.OrdinalIgnoreCase))
        {
            ++_quotaGeneration;
            _lastQuota = (_lastQuota ?? new AiQuotaStatus()) with
            {
                Silenced = true,
                SilencedUntil = mod.SilencedUntil,
                LastAbuseReason = mod.Reason
            };
            UpdateHeaderBadges();
        }
        else
        {
            _warningDays = mod.SilenceDays;
            UpdateModerationStrip(null);
        }
    }

    private async Task SendCurrentInputAsync(AiErrorContext? diagnostic = null, AiTurnRecovery? resume = null)
    {
        if (IsBusy || !_isOpen || _isClosing || !IsLoaded) return;
        if (diagnostic is not null && _pendingAttachments.Count != 0) return;
        var submission = new AiComposerSubmission(InputBox.Text, _draftRevision,
            _conversationGeneration, _animationGeneration, _pendingAttachments.ToArray());
        string text = resume?.Question ?? (diagnostic is null ? submission.Draft.Trim() : AiErrorContextFormatter.FormatDiagnosticPrompt(diagnostic));
        if (resume is not null && (!resume.CanResume || !ReferenceEquals(resume, _lastOperation) ||
            resume.ConversationId != _activeLocalConversationId || resume.Scope != _activeConversationScope)) return;
        if (text.Length == 0 && _pendingAttachments.Count != 0)
            text = T("aiAttachmentsOnlyPrompt", "请查看我附加的文件并协助处理。");
        if (text.Length == 0 || _importing || _isStreaming || _isPreparingSkills || _isResettingConversation)
            return;

        if (!_injectingIssueFollowUp && diagnostic is null && resume is null &&
            AiIssueFollowUpStore.TryParseFollowUpRequest(text, out string followUpSource, out int followUpNumber))
        {
            await RequestIssueFollowUpAsync(followUpSource, followUpNumber).ConfigureAwait(true);
            InputBox.Text = string.Empty;
            return;
        }
        if (!_injectingIssueFollowUp && diagnostic is null && resume is null && IsIssueFollowUpStopRequest(text) &&
            CurrentFollowUp() is { } currentFollowUp)
        {
            AiIssueFollowUpStore.Cancel(currentFollowUp.Id);
            SetFollowUpAttention(false);
            InputBox.Text = string.Empty;
            ShowErrorInfoBar("action", T("aiFollowUpDisabled", "已停止这个 Issue 的主动跟进。"), null);
            return;
        }

        if (text.Length > AiConversationLimits.MaxContextChars)
        {
            ShowErrorInfoBar("context_too_large", T("aiContextTooLarge", "本轮对话内容过长，请缩短输入或减少工具返回的数据。"), null);
            return;
        }
        if (!LauncherAiSettingsStore.TryLoad(out var current) || resume is not null && !resume.SourcesAllowed(current))
        {
            ShowErrorInfoBar("permissions_unavailable", T("aiEvidencePermissions", "无法确认本轮所需的权限，已停止发送。请检查 AI 接入设置，或重新发起排查。"), null);
            return;
        }
        _settings = current;
        SynchronizeOfficialDisclosure();
        if (NeedsAcknowledgement) return;
        UpdateAttachmentButton();
        if (ConversationScopeChanged(_settings) || _conversationMode != _settings.Mode)
        {
            await ResetConversationAsync().ConfigureAwait(true);
            return; // Never carry a captured prompt over an account or provider change.
        }
        UpdateHeaderBadges();
        if (OfficialPaused) return;
        if (_settings.Mode == AiServiceMode.Official &&
            AiOfficialAccessPolicy.IsOfficialModelLocked(LauncherAuth.IsSignedIn))
        {
            ShowErrorInfoBar("auth_required", T("aiQuotaLoginRequired", "请先登录启动器账号解锁官方模型（哦鲸鲸），或切换为自定义 API。"), null);
            return;
        }
        if (_settings.Mode == AiServiceMode.Official && !InputBox.IsEnabled) return;
        if (resume is null && diagnostic is null && _pendingAttachments.Count == 0 && _settings.AllowLauncherTools &&
            text == T("aiQuickPromptDirs", "打开目录设置页") && _orchestrator.LocalProtocolDispatch is { } dispatch)
        {
            if (dispatch(new LauncherProtocolRequest(LauncherProtocolActivation.OpenPage, Target: "settings/directories")))
            {
                InputBox.Text = string.Empty;
                return;
            }
        }
        InlineStatusInfoBar.IsOpen = false;
        ClearModerationWarning();
        LastReplySucceeded = false;
        IsBusy = true;
        try
        {
            BusyChanged?.Invoke(this, true);
            await SendTurnAsync(submission, text, diagnostic, resume);
        }
        finally
        {
            IsBusy = false;
            BusyChanged?.Invoke(this, false);
        }
    }

    private async Task SendTurnAsync(AiComposerSubmission submission, string text, AiErrorContext? diagnostic, AiTurnRecovery? resume)
    {
        bool persistConversation = diagnostic is null && resume?.Diagnostic != true;
        bool localSettings = resume is null && persistConversation && submission.Attachments.Length == 0 &&
            _settings.AllowLauncherTools && text == T("aiQuickPromptSettings", "查看当前启动器配置");
        bool localShaders = resume is null && persistConversation && submission.Attachments.Length == 0 &&
            _settings.AllowLauncherTools && text == T("aiQuickPromptShaders", "检查着色器缓存");
        if (resume is null && !localSettings && !localShaders && !_skillsCheckedForConversation)
        {
            int preparationGeneration = _conversationGeneration;
            string preparationScope = _activeConversationScope;
            AiServiceMode preparationMode = _settings.Mode;
            _isPreparingSkills = true;
            UpdateAttachmentButton();
            SendOrStopButton.IsEnabled = false;
            using var preparation = _skillPreparation = new CancellationTokenSource();
            try
            {
                await EnsureOfficialSkillsFreshAsync(preparation.Token).ConfigureAwait(true);
                if (preparation.IsCancellationRequested) return;
            }
            finally
            {
                _skillPreparation = null;
                _isPreparingSkills = false;
                UpdateAttachmentButton();
                if (!_isStreaming) SendOrStopButton.IsEnabled = InputBox.IsEnabled;
            }
            if (preparationGeneration != _conversationGeneration || preparationScope != _activeConversationScope ||
                preparationMode != _settings.Mode || !LauncherAiSettingsStore.TryLoad(out var afterPreparation) ||
                ConversationScopeChanged(afterPreparation) || _settings != afterPreparation)
                return;
        }

        if (OfficialPaused || NeedsAcknowledgement || !IsLoaded || !InputBox.IsEnabled ||
            !submission.StillCurrent(_conversationGeneration, _pendingAttachments)) return;
        if (diagnostic is not null)
        {
            if (!ReferenceEquals(_pendingErrorContext, diagnostic)) return;
            _pendingErrorContext = null;
            UpdatePendingErrorBanner();
        }
        else if (resume is null && submission.OwnsDraft(InputBox.Text, _draftRevision))
        {
            InputBox.Text = string.Empty;
        }
        long clearedRevision = _draftRevision;
        var turnAttachments = resume is null ? submission.Attachments : [];
        if (resume is null) ClearComposerAttachments();
        EmptyStatePanel.Visibility = Visibility.Collapsed;
        MessagesPanel.Visibility = Visibility.Visible;

        _transcriptFollow = new();
        _lastFailedPrompt = null;
        SetScrollToBottomVisible(false, immediate: true);
        string transcriptText = turnAttachments.Length == 0 ? text : text + Environment.NewLine + string.Join(Environment.NewLine, turnAttachments.Select(file => "[" + file.FileName + "]"));
        if (resume is null || _orchestrator.History.LastOrDefault()?.Role != "tool") AppendUserBubble(transcriptText);
        var (assistantBubbleText, toolStack, actionStack) = AppendAssistantBubblePlaceholder();
        var turnMode = _settings.Mode;
        var turnSettings = _settings;
        var operation = turnMode == AiServiceMode.Official && !localSettings && !localShaders
            ? resume is null
                ? AiTurnRecovery.New(_activeConversationScope, _activeLocalConversationId, _orchestrator.SessionId, text,
                    _lastOperation?.SourcesAllowed(turnSettings) == true ? _lastOperation : null)
                : resume with { AttemptIndex = resume.AttemptIndex + 1, Updated = DateTimeOffset.UtcNow }
            : null;
        var store = RecoveryStore;
        bool saveFailed = false;
        string endStatus = "interrupted";
        if (operation is not null && resume is not null) saveFailed = !store.Save(operation);
        _stopRequested = false;
        TurnActions.Visibility = Visibility.Collapsed;
        var reasoning = turnMode == AiServiceMode.Official ? AiReasoningPolicy.Official : _reasoningEffort;
        _suppressActivityTerminal = false;
        _outputSpeed = null;
        bool turnEnded = false;
        var imports = new AiImportReceipt();
        var timeline = new TurnTimeline(this, toolStack, text);
        timeline.Think();
        var streamedBuffer = new AiStreamPreview();
        var dispatcher = DispatcherQueue;
        var previewTimer = dispatcher.CreateTimer();
        var memes = AiOfficialMemeCatalog.Empty;

        int turnGeneration = _conversationGeneration;
        long revision = ++_turnRevision;
        SetStreamingState(true);
        _activeTurnCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeTurnRecovery = store;
        _turnCts = new CancellationTokenSource();
        _turnDrawerGeneration = submission.Drawer;
        var ct = _turnCts.Token;
        bool CurrentTurn() => revision == _turnRevision && !ct.IsCancellationRequested &&
            turnGeneration == _conversationGeneration && IsLoaded;
        bool ActiveTurn() => !turnEnded && CurrentTurn();
        void RenderPreview(DispatcherQueueTimer sender, object args)
        {
            // Leave the buffer pending while hidden. Subsequent chunks coalesce without
            // dispatching more layout work. Opening the same turn flushes it once.
            if (!ActiveTurn() || sender != previewTimer || !_isOpen || _isClosing) return;
            string preview = AiReplyPresentation.Streaming(streamedBuffer.Snapshot());
            if (preview.Contains('[')) preview = memes.ParseAssistantReply(turnMode, preview).Text;
            if (string.IsNullOrWhiteSpace(preview)) return;
            assistantBubbleText.Text = preview;
            if (_activityActive)
            {
                timeline.Finish(ActivityText("aiActivityDone"));
                StopActivity();
                ShowActivityTerminal("writing");
            }
            ScrollToBottom();
        }
        void BindPreviewTimer()
        {
            previewTimer.Interval = TimeSpan.FromMilliseconds(40);
            previewTimer.IsRepeating = false;
            previewTimer.Tick += RenderPreview;
        }
        BindPreviewTimer();
        void ResumePreview(object? sender, EventArgs args)
        {
            if (ActiveTurn()) previewTimer.Start();
        }
        Opened += ResumePreview;

        void ReportTool(AiToolExecutionUpdate update)
        {
            void Render()
            {
                if (!ActiveTurn()) return;
                timeline.Tool(update);
                if (update.IsCompleted) timeline.Think();
                ScrollToBottom();
            }
            // A cached tool and the next response may complete in the same UI turn.
            if (dispatcher.HasThreadAccess) Render();
            else dispatcher.TryEnqueue(Render);
        }

        async Task CommitPreambleAsync(string roundText, CancellationToken token)
        {
            var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (!ActiveTurn() || token.IsCancellationRequested)
                    {
                        committed.TrySetCanceled(token);
                        return;
                    }
                    // A timer tick or scheduled start may still be queued for this round.
                    // Give the next round a distinct buffer and timer before allowing tools to run.
                    previewTimer.Stop();
                    previewTimer.Tick -= RenderPreview;
                    streamedBuffer = new AiStreamPreview();
                    previewTimer = dispatcher.CreateTimer();
                    BindPreviewTimer();
                    assistantBubbleText.Text = string.Empty;
                    string note = AiReplyPresentation.StripActions(memes.ParseAssistantReply(turnMode, roundText).Text, out _).Trim();
                    if (note.Length != 0)
                    {
                        if (timeline.HasSteps)
                        {
                            timeline.Finish(ActivityText("aiActivityDone"));
                            timeline = new TurnTimeline(this, toolStack, text);
                        }
                        timeline.InsertNote(toolStack, note);
                        timeline.Think();
                        ScrollToBottom();
                    }
                    committed.TrySetResult();
                }
                catch (Exception ex) { committed.TrySetException(ex); }
            })) throw new OperationCanceledException(token);
            await committed.Task.WaitAsync(token).ConfigureAwait(false);
        }

        try
        {
            var memory = persistConversation && CanUseMemory() &&
                MemoryStore.TryRead(out bool enabled, out var preferences) && enabled
                ? new AiTurnMemory(preferences) : null;
            var callbacks = new AiTurnCallbacks
            {
                Operation = operation,
                Translate = T,
                PermissionsCurrent = () => LauncherAiSettingsStore.TryLoad(out var live) && turnSettings == live &&
                    (resume is null || resume.SourcesAllowed(live)),
                Diagnostic = diagnostic,
                Checkpoint = state =>
                {
                    operation = state;
                    saveFailed = !store.Save(state);
                    if (saveFailed) store.Delete(state.ConversationId);
                },
                Memory = memory,
                ImportReceipt = imports,
                OnContextTrimmed = () => dispatcher.TryEnqueue(() =>
                {
                    if (ActiveTurn()) timeline.Trimmed();
                }),
                OnUsage = (prompt, speed) => dispatcher.TryEnqueue(() =>
                {
                    if (!CurrentTurn()) return;
                    if (prompt is >= 0) _promptTokens = prompt;
                    if (speed is >= 0) _outputSpeed = speed;
                    UpdateComposerStatus();
                }),
                OnTextDelta = chunk =>
                {
                    var buffer = streamedBuffer;
                    if (ct.IsCancellationRequested || !buffer.Append(chunk)) return;
                    dispatcher.TryEnqueue(() =>
                    {
                        if (ActiveTurn() && buffer == streamedBuffer) previewTimer.Start();
                    });
                },
                OnToolPreambleAsync = CommitPreambleAsync,
                OnToolUpdate = ReportTool,
                OnQuotaUpdated = quota => dispatcher.TryEnqueue(() =>
                {
                    if (!CurrentTurn()) return;
                    ++_quotaGeneration;
                    _lastQuota = quota;
                    UpdateHeaderBadges();
                }),
                OnModeration = mod => dispatcher.TryEnqueue(() =>
                {
                    if (!CurrentTurn()) return;
                    ApplyModeration(mod);
                })
            };

            if (resume is not null)
                await _orchestrator.ResumeConclusionAsync(operation!, callbacks, ct).ConfigureAwait(true);
            else if (localSettings || localShaders)
            {
                string replyText = await BuildLocalOverviewAsync(localShaders, ct);
                if (!CurrentTurn() || ConversationScopeChanged(LauncherAiSettingsStore.Load())) return;
                _orchestrator.AppendLocalTurn(text, replyText, turnMode == AiServiceMode.Official);
            }
            else
            {
                memes = await LoadMemeCatalogAsync(turnMode, ct);
                if (!CurrentTurn() || ConversationScopeChanged(LauncherAiSettingsStore.Load())) return;
                await _orchestrator.SendUserMessageAsync(text, turnSettings, callbacks, ct, turnAttachments, reasoning, memes).ConfigureAwait(true);
            }

            if (!CurrentTurn()) return;
            // The last UI delta can still be queued when the HTTP task completes.
            // Only assistant text from this turn belongs in the reply, never tool payloads.
            turnEnded = true;
            int turnStart = _orchestrator.LastTurnStart;
            string finalText = AiReplyPresentation.FinalAnswer(_orchestrator.History, turnStart);
            assistantBubbleText.Text = string.Empty;
            var reply = memes.ParseAssistantReply(turnMode, finalText);
            if (!string.IsNullOrWhiteSpace(finalText) || imports.HasResults)
            {
                RenderAnswer(assistantBubbleText, CleanAssistantTextAndRenderActions(reply.Text, actionStack, text, imports,
                    localSettings || localShaders ? null : _orchestrator.CompletedInvestigation));
                await RenderOfficialMemesAsync(reply.Memes, actionStack, turnGeneration, ct);
            }
            AttachLocalUndoIfAvailable(actionStack);
            AttachDataMigrationRestartIfPending(actionStack);
            if (actionStack.Children.Count > 0 && actionStack.Parent is StackPanel bubble) bubble.Visibility = Visibility.Visible;
            if (turnGeneration != _conversationGeneration || ct.IsCancellationRequested) return;
            if (persistConversation && PersistConversationTurn(turnMode, turnStart) &&
                memory?.Candidate is { } candidate && !string.IsNullOrWhiteSpace(finalText) &&
                CanUseMemory() && !ConversationScopeChanged(LauncherAiSettingsStore.Load()) &&
                MemoryStore.TryAddProposal(_activeLocalConversationId, _orchestrator.History[turnStart], candidate,
                    turnMode == AiServiceMode.Custom ? turnSettings.GetDecryptedApiKey() : null))
            {
                var saved = new HyperlinkButton
                {
                    Content = T("aiMemorySaved", "已记住一条偏好 · 管理"),
                    FontSize = 12, Padding = new Thickness(0, 2, 0, 2)
                };
                saved.Click += async (_, _) => await ShowMemoryDialogAsync();
                actionStack.Children.Add(saved);
            }
            LastReplySucceeded = !string.IsNullOrWhiteSpace(finalText) &&
                (!string.IsNullOrWhiteSpace(assistantBubbleText.Text) || actionStack.Children.Count > 0);
            if (!LastReplySucceeded) assistantBubbleText.Text = T("aiEmptyReply", "模型未返回文本。");
            endStatus = LastReplySucceeded ? "completed" : "empty";
            if (endStatus == "completed" && operation is not null)
            {
                string advice = AiReplyPresentation.StripActions(reply.Text, out _);
                operation = operation with { Answer = AiTurnRecovery.Clean(advice, 700), Updated = DateTimeOffset.UtcNow };
            }
            ShowActivityTerminal("done");
            LiveAnnouncementText.Text = LastReplySucceeded ? T("aiResponseAvailable", "AI 回复已就绪。") : assistantBubbleText.Text;
            if (LastReplySucceeded && (!_isOpen || _isClosing) && CurrentTurn())
                NotifyBackgroundReply(turnSettings, turnStart, memes);
        }
        catch (OperationCanceledException)
        {
            if (turnGeneration != _conversationGeneration) return;
            ShowActivityTerminal("stopped");
            if (string.IsNullOrWhiteSpace(assistantBubbleText.Text))
                assistantBubbleText.Text = T("aiStopped", "已停止生成。");
            LiveAnnouncementText.Text = T("aiStopped", "已停止生成。");
        }
        catch (AiApiException apiEx)
        {
            if (turnGeneration != _conversationGeneration) return;
            // Restore only rejected input. An ambiguous transport failure or a
            // stopped turn must never silently attach a file to the next prompt.
            if (apiEx.ErrorCode is "context_too_large" or "missing_model" or "invalid_base_url" &&
                turnAttachments.Length > 0 && IsLoaded && !_isResettingConversation &&
                submission.Drawer == _animationGeneration && !ConversationScopeChanged(LauncherAiSettingsStore.Load()) &&
                _pendingAttachments.Count == 0 && _draftRevision == clearedRevision && InputBox.Text.Length == 0)
            {
                _pendingAttachments.AddRange(turnAttachments);
                InputBox.Text = submission.Draft;
                InputBox.SelectionStart = InputBox.Text.Length;
            }
            ShowActivityTerminal("error");
            if (turnMode == AiServiceMode.Official && apiEx.QuotaStatus is not null)
            {
                ++_quotaGeneration;
                // A rejected request can omit the other quota windows. Keep
                // personal balances until a fresh projection arrives.
                _lastQuota = apiEx.ErrorCode == "global_quota_exceeded" && _lastQuota is { } previous
                    ? previous with
                    {
                        GlobalDailyResetAt = apiEx.QuotaStatus.GlobalDailyResetAt,
                        GlobalDailyRemainingTokens = apiEx.QuotaStatus.GlobalDailyRemainingTokens,
                        GlobalDailyTokenLimit = apiEx.QuotaStatus.GlobalDailyTokenLimit
                    }
                    : apiEx.QuotaStatus;
                UpdateHeaderBadges();
                if (apiEx.ErrorCode == "global_quota_exceeded")
                    _ = RefreshHeaderQuotaAsync(preserveError: true);
                // A restriction is already shown in the strip. Do not echo the raw server text into chat.
                if (_lastQuota.Silenced || _lastQuota.Banned) return;
            }
            string message = apiEx.ErrorCode switch
            {
                _ when apiEx.StatusCode == 524 => ActivityText("aiGatewayTimeout"),
                "daily_quota_exceeded" => T("aiQuotaCap", "当前额度已用完"),
                "global_quota_exceeded" => T("aiQuotaGlobalCap", "全站剩余额度暂不足以完成本次请求。请缩短对话或稍后重试。"),
                "response_too_large" => T("aiResponseTooLarge", apiEx.Message),
                "context_too_large" => T("aiContextTooLarge", apiEx.Message),
                _ when (turnMode == AiServiceMode.Official || apiEx.ErrorCode == "invalid_tool_call") &&
                    AiErrorGuidance.ForOfficialStreamCode(apiEx.ErrorCode) is { } guidance =>
                    T(guidance.Key, guidance.Fallback),
                _ => apiEx.Message
            };
            if (turnMode == AiServiceMode.Custom && resume is null && diagnostic is null && turnAttachments.Length == 0)
                _lastFailedPrompt = text;
            ShowErrorInfoBar(apiEx.ErrorCode, message, apiEx.QuotaStatus);
            if (apiEx.ErrorCode is "invalid_tool_call" or "stream_incomplete" || string.IsNullOrWhiteSpace(assistantBubbleText.Text))
                assistantBubbleText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiFailure", "请求未完成：{0}"), message);
            LiveAnnouncementText.Text = T("aiRequestError", "AI 请求未完成");
        }
        catch (Exception ex)
        {
            if (turnGeneration != _conversationGeneration) return;
            ShowActivityTerminal("error");
            if (turnMode == AiServiceMode.Custom && resume is null && diagnostic is null && turnAttachments.Length == 0)
                _lastFailedPrompt = text;
            ShowErrorInfoBar("error", ex.Message, null);
            if (string.IsNullOrWhiteSpace(assistantBubbleText.Text))
                assistantBubbleText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiFailure", "请求未完成：{0}"), ex.Message);
            LiveAnnouncementText.Text = T("aiRequestError", "AI 请求未完成");
        }
        finally
        {
            turnEnded = true;
            Opened -= ResumePreview;
            try
            {
                previewTimer.Stop();
                previewTimer.Tick -= RenderPreview;
                // A committed import survives an empty answer, cancellation or an upstream failure.
                if (revision == _turnRevision && turnGeneration == _conversationGeneration && IsLoaded &&
                    actionStack.Children.Count == 0 && (imports.HasResults || _orchestrator.SettingsUndo.Available(_orchestrator.SessionId) || _dataMigrationPendingRestart))
                {
                    if (imports.HasResults) CleanAssistantTextAndRenderActions("", actionStack, imports: imports);
                    AttachLocalUndoIfAvailable(actionStack);
                    AttachDataMigrationRestartIfPending(actionStack);
                    if (actionStack.Children.Count > 0 && actionStack.Parent is StackPanel receiptBubble) receiptBubble.Visibility = Visibility.Visible;
                }
                timeline.Finish(_suppressActivityTerminal ? ActivityText("aiActivityStopped") : ActivityLabel.Text);
                StopActivity();
                SetStreamingState(false);
                if (operation is not null)
                {
                    if (_stopRequested) endStatus = "cancelled";
                    bool offered = endStatus == "completed" && operation.Answer is { Length: > 0 } &&
                        (operation.Diagnostic || operation.Investigation != null || operation.LastResult is not null ||
                         operation.Evidence.Contains("diagnos", StringComparison.Ordinal));
                    bool keep = offered || (endStatus is "interrupted" or "empty") &&
                        (operation.CanResume || operation.Unconfirmed is not null);
                    if (keep) saveFailed = !store.Save(operation);
                    else store.Delete(operation.ConversationId);
                    if (turnGeneration == _conversationGeneration && !ConversationScopeChanged(turnSettings))
                    {
                        _lastOperation = keep ? operation : null;
                        _recoverySaveFailed = saveFailed;
                        UpdateTurnActions();
                        var receipt = AiProtocolClient.ReportTurnAsync(operation, endStatus,
                            offered && TurnActions.Visibility == Visibility.Visible);
                        _completionReceipt = offered ? (operation.OperationId, operation.AttemptIndex, receipt) : null;
                    }
                }
                if (turnGeneration == _conversationGeneration && IsLoaded) ScrollToBottom();
            }
            finally
            {
                _isStreaming = false;
                _turnCts?.Dispose();
                _turnCts = null;
                _activeTurnRecovery = null;
                _activeTurnCompletion?.TrySetResult();
                _activeTurnCompletion = null;
            }
        }
    }

    private void NotifyBackgroundReply(LauncherAiSettings settings, int turnStart, AiOfficialMemeCatalog memes)
    {
        try
        {
            if (!_windowSettings.Current.Notifications.Allows(LauncherInfoWindowClient.AiReplyId) ||
                ConversationScopeChanged(LauncherAiSettingsStore.Load())) return;
            // Use only the final answer, with the same tool/log and key filtering as saved conversations.
            var turn = AiConversationStore.ProjectTurn(_orchestrator.History, turnStart,
                settings.Mode == AiServiceMode.Custom ? settings.GetDecryptedApiKey() : null);
            string answer = turn.Length == 2 ? memes.ParseAssistantReply(settings.Mode, turn[1].Text).Text : "";
            string preview = AiReplyPresentation.NotificationPreview(answer);
            BackgroundReplyReady?.Invoke(this, preview.Length > 0 ? preview :
                T("aiOpenReply", "打开 AI 面板查看回复。"));
        }
        catch (Exception ex)
        {
            // A failed preview must not turn an already completed answer into a failed request.
            System.Diagnostics.Trace.TraceWarning("AI reply notification: " + ex.GetType().Name);
        }
    }

    private void ShowErrorInfoBar(string code, string message, AiQuotaStatus? quota)
    {
        InlineStatusActionButton.Visibility = code is "attachment_invalid" or "undo_info" ? Visibility.Collapsed : Visibility.Visible;
        if (code == "attachment_invalid")
        {
            _statusActionKind = "attachment";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Warning;
            InlineStatusInfoBar.Title = T("aiAttachmentFailed", "未添加文件");
            InlineStatusInfoBar.Message = message;
        }
        else if (code == "undo_info")
        {
            _statusActionKind = "undo";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Informational;
            InlineStatusInfoBar.Title = T("aiUndoSettingsApply", "备份并撤销");
            InlineStatusInfoBar.Message = message;
        }
        else if (code == "data_restart")
        {
            _statusActionKind = "restart";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Informational;
            InlineStatusInfoBar.Title = T("aiDataRestartTitle", "需要重启启动器");
            InlineStatusInfoBar.Message = message;
            InlineStatusActionButton.Content = T("aiRestartNow", "立即重启启动器");
        }
        else if (code == "ip_direct_paused")
        {
            _statusActionKind = "connection";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Warning;
            InlineStatusInfoBar.Title = T("aiPaused", "已暂停");
            InlineStatusInfoBar.Message = message;
            InlineStatusActionButton.Content = T("aiOpenConnectionSettings", "前往连接设置");
        }
        else if (code == "auth_required")
        {
            _statusActionKind = "account";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Informational;
            InlineStatusInfoBar.Title = T("aiSignInTitle", "需要登录账号");
            InlineStatusInfoBar.Message = message;
            InlineStatusActionButton.Content = T("aiQuotaLoginAction", "登录账号");
        }
        else if (code is "five_hour_quota_exceeded" or "weekly_quota_exceeded" or "global_quota_exceeded")
        {
            _statusActionKind = "settings";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Warning;
            InlineStatusInfoBar.Title = code switch
            {
                "global_quota_exceeded" => T("aiQuotaGlobalDay", "全站今日额度"),
                "five_hour_quota_exceeded" => T("aiQuotaFiveHours", "5 小时额度"),
                _ => T("aiQuotaSevenDays", "7 天额度")
            };
            InlineStatusInfoBar.Message = message;
            InlineStatusActionButton.Content = T("aiQuotaSwitchCustom", "去配置自定义 API");
        }
        else if (_settings.Mode == AiServiceMode.Custom)
        {
            bool configError = code is "missing_model" or "invalid_base_url" or "unauthorized" or "forbidden" or "invalid_api_key";
            bool canRetry = !configError && !string.IsNullOrWhiteSpace(_lastFailedPrompt) && _pendingAttachments.Count == 0;
            _statusActionKind = canRetry ? "retry" : "settings";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Warning;
            InlineStatusInfoBar.Title = T("aiRequestError", "AI 请求未完成");
            InlineStatusInfoBar.Message = message;
            InlineStatusActionButton.Content = canRetry
                ? T("aiRetryRequest", "重试")
                : T("aiCheckAiSettings", "检查 AI 设置");
        }
        else
        {
            _statusActionKind = "settings";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Warning;
            InlineStatusInfoBar.Title = T("aiRequestError", "AI 请求未完成");
            InlineStatusInfoBar.Message = message;
            InlineStatusActionButton.Content = T("aiQuotaSwitchCustom", "去配置自定义 API");
        }
        InlineStatusInfoBar.IsOpen = true;
        LiveAnnouncementText.Text = InlineStatusInfoBar.Title + ". " + InlineStatusInfoBar.Message;
    }

    private void AppendUserBubble(string text)
    {
        var bubble = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(38, 0, 0, 0),
            Background = (Brush)Resources["AiAccentBrush"],
            Padding = new Thickness(13, 10, 13, 10),
            CornerRadius = ComposerBar.CornerRadius.TopLeft > 0 ? new CornerRadius(12, 12, 3, 12) : new CornerRadius(0),
            Child = new TextBlock
            {
                Text = text, FontSize = 13.5, LineHeight = 21, TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true, Foreground = (Brush)Resources["AiAccentTextBrush"]
            }
        };
        AutomationProperties.SetName(bubble, T("aiTranscriptYou", "你"));
        // Each displayed turn is one user bubble followed by one assistant stack.
        while (MessagesPanel.Children.Count >= 2 * AiConversationLimits.MaxTurns)
        {
            MessagesPanel.Children.RemoveAt(0);
            MessagesPanel.Children.RemoveAt(0);
        }
        MessagesPanel.Children.Add(bubble);
        AnimateMessageEntry(bubble);
        ScrollToBottom();
    }

    private (TextBlock Text, StackPanel ToolStack, StackPanel Actions) AppendAssistantBubblePlaceholder()
    {
        var content = new StackPanel { Spacing = 9 };
        var toolStack = new StackPanel { Spacing = 2, Visibility = Visibility.Collapsed };
        var text = new TextBlock
        {
            FontSize = 13.5, LineHeight = 21, TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true, Foreground = (Brush)Resources["AiTextBrush"]
        };
        var actions = new StackPanel { Spacing = 5 };
        var reply = new StackPanel
        {
            Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 16, 0),
            BorderThickness = new Thickness(1), BorderBrush = (Brush)Resources["AiLineBrush"],
            CornerRadius = ComposerBar.CornerRadius.TopLeft > 0 ? new CornerRadius(12, 12, 12, 3) : new CornerRadius(0),
            Background = (Brush)Resources["AiCardBrush"], Visibility = Visibility.Collapsed
        };
        text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            reply.Visibility = string.IsNullOrEmpty(text.Text) && actions.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible);
        AutomationProperties.SetName(reply, _settings.Mode == AiServiceMode.Official
            ? T("aiPersonaDefault", "哦鲸鲸") : T("aiTranscriptAssistant", "助手"));
        reply.Children.Add(text);
        reply.Children.Add(actions);
        content.Children.Add(toolStack);
        content.Children.Add(reply);
        MessagesPanel.Children.Add(content);
        AnimateMessageEntry(content);
        ScrollToBottom();
        return (text, toolStack, actions);
    }

    private string ActivityText(string key)
    {
        string resourceKey = key + "." + _activityLanguage;
        return Resources.TryGetValue(resourceKey, out object value) && value is string text
            ? text : T("aiThinking", "思考中…");
    }

    private void StartActivity(string summary)
    {
        // A tool may start while the previous row is still fading out. Cancel that exit on re-entry.
        bool entering = !_activityActive || ActivityRow.Visibility != Visibility.Visible;
        _activityActive = true;
        ActivityRow.Visibility = Visibility.Visible;
        if (entering)
        {
            _tailFrame = 0;
            TailOffset.X = TailOffset.Y = 0;
            AnimateActivityRow(show: true);
        }
        ActivityLabel.Text = summary;
        AutomationProperties.SetName(ActivityRow, summary);
        TransitionStatus(ActivityDetail, summary);
        UpdateActivityMotion();
    }

    // The timeline owns the final wording. Only swap glyphs once the old line has faded.
    private void TransitionStatus(TextBlock target, string text, TextBlock? previous = null)
    {
        if (_statusTarget == target && _nextStatus == text) return;
        if (_statusTarget != target)
        {
            if (previous is not null)
            {
                target.Text = previous.Text;
                target.Foreground = previous.Foreground;
                if (previous.Clip is RectangleGeometry clip) target.Clip = new RectangleGeometry { Rect = clip.Rect };
                target.Opacity = previous.Opacity;
            }
            CompleteStatusTransition();
        }
        _nextStatus = text;
        if (_reduceMotion || _highContrast || !_isOpen || _isClosing || !IsLoaded || target.Text == text)
        {
            _statusTarget = target;
            CompleteStatusTransition();
            return;
        }
        // Coalesce rapid tool events without restarting the fade or queuing stale labels.
        if (_statusTarget == target && _fadingStatus) return;
        if (_statusTarget is null) CompositionTarget.Rendering += RenderStatusTransition;
        _statusTarget = target;
        _statusStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _fadingStatus = target.Text.Length != 0 && target.Opacity > 0;
        if (!_fadingStatus) RevealStatus(target);
    }

    private void RevealStatus(TextBlock target)
    {
        _fadingStatus = false;
        _statusStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var muted = ((SolidColorBrush)Resources["AiMutedBrush"]).Color;
        var stops = _statusSweep.GradientStops;
        stops.Clear();
        stops.Add(new GradientStop { Color = muted, Offset = 0 });
        stops.Add(new GradientStop { Color = ((SolidColorBrush)Resources["AiTitleBrush"]).Color, Offset = .14 });
        stops.Add(new GradientStop { Color = Color.FromArgb(0, muted.R, muted.G, muted.B), Offset = .30 });
        _statusSweep.StartPoint = new(-.30, 0);
        _statusSweep.EndPoint = new(.70, 0);
        // Font fallback can paint punctuation as a separate run. Clip the whole line
        // so an ellipsis cannot appear to the right of the moving highlight.
        target.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, 0, 0) };
        target.Foreground = _statusSweep;
        target.Text = _nextStatus;
        target.Opacity = 1;
    }

    private void RenderStatusTransition(object? sender, object args)
    {
        if (_statusTarget is not { } target) return;
        bool fast = _motionEffects == AppearanceMotionEffects.Speed;
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(_statusStart).TotalMilliseconds;
        if (_fadingStatus)
        {
            double fade = Math.Min(1, ms / (fast ? 65 : 100));
            target.Opacity = Math.Min(target.Opacity, 1 - fade * fade);
            if (fade >= 1) RevealStatus(target);
            return;
        }
        double t = Math.Min(1, ms / (fast ? 260 : 460));
        if (t >= 1)
        {
            CompleteStatusTransition();
            return;
        }
        // Move the whole gradient beyond both edges so the unrevealed suffix is transparent.
        double x = 1.30 * t * (1.4 - .4 * t) - .30;
        _statusSweep.StartPoint = new(x, 0);
        _statusSweep.EndPoint = new(x + 1, 0);
        if (target.Clip is RectangleGeometry clip)
            clip.Rect = new Windows.Foundation.Rect(0, 0, target.ActualWidth * Math.Clamp(x + .30, 0, 1), target.ActualHeight);
    }

    private void CompleteStatusTransition()
    {
        if (_statusTarget is not { } target) return;
        CompositionTarget.Rendering -= RenderStatusTransition;
        _statusTarget = null;
        target.Clip = null;
        target.Text = _nextStatus;
        target.Opacity = 1;
        target.Foreground = (Brush)Resources["AiMutedBrush"];
    }

    private void ShowActivityTerminal(string state)
    {
        if (_suppressActivityTerminal) return;
        _activityActive = false;
        _activityTimer.Stop();
        ActivityLabel.Text = ActivityText(state switch
        {
            "done" => "aiActivityDone", "stopped" => "aiActivityStopped",
            "error" => "aiActivityError", _ => "aiActivityWriting"
        });
        AutomationProperties.SetName(ActivityRow, ActivityLabel.Text);
    }

    private void StopActivity()
    {
        _activityActive = false;
        _activityTimer.Stop();
        if (_statusTarget == ActivityDetail) CompleteStatusTransition();
        ActivityDetail.Text = string.Empty;
        AnimateActivityRow(show: false);
    }

    private void AnimateActivityRow(bool show)
    {
        int generation = ++_activityAnimationGeneration;
        _activityStoryboard?.Stop();
        _activityStoryboard = null;
        if (_reduceMotion || (!show && ActivityRow.Visibility != Visibility.Visible))
        {
            ActivityRow.Opacity = show ? 1 : 0;
            ActivityTranslation.Y = show ? 0 : 3;
            if (!show) ActivityRow.Visibility = Visibility.Collapsed;
            return;
        }
        if (show)
        {
            ActivityRow.Opacity = 0;
            ActivityTranslation.Y = 3;
        }
        var storyboard = new Storyboard();
        var opacity = new DoubleAnimation
        {
            To = show ? 1 : 0, Duration = TimeSpan.FromMilliseconds(show ? 150 : 110),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(opacity, ActivityRow);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        storyboard.Children.Add(opacity);
        var offset = new DoubleAnimation
        {
            To = show ? 0 : 3, Duration = TimeSpan.FromMilliseconds(show ? 170 : 110),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(offset, ActivityTranslation);
        Storyboard.SetTargetProperty(offset, "Y");
        storyboard.Children.Add(offset);
        storyboard.Completed += (_, _) =>
        {
            if (generation != _activityAnimationGeneration) return;
            _activityStoryboard = null;
            if (!show) ActivityRow.Visibility = Visibility.Collapsed;
        };
        _activityStoryboard = storyboard;
        storyboard.Begin();
    }

    private void UpdateActivityMotion()
    {
        if (_reduceMotion || !_activityActive || !_isOpen || _isClosing || ActivityRow.Visibility != Visibility.Visible)
        {
            _activityTimer.Stop();
            _tailFrame = 0;
            TailOffset.X = 0;
            TailOffset.Y = 0;
            return;
        }
        if (!_activityTimer.IsRunning)
            _activityTimer.Start();
    }

    private void AdvanceActivity()
    {
        if (!_activityActive || _reduceMotion)
        {
            UpdateActivityMotion();
            return;
        }
        _tailFrame = (_tailFrame + 1) % 24;
        TailOffset.X = -(_tailFrame % 6) * 25;
        TailOffset.Y = -(_tailFrame / 6) * 20;
    }

    private void Drawer_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool sessionsWereOpen = IsConversationSessionsOpen;
        EndDrawerIntro();
        if (!_isOpen || _isClosing || _sessionMenuOpen || _importing || _attachmentMenuOpen) return;
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            SoundRequested?.Invoke(this, "back");
            if (sessionsWereOpen) CollapseSessions();
            else Dismiss();
            return;
        }
        if (e.Key != VirtualKey.Tab)
            return;

        var stops = GetDrawerFocusStops();
        if (stops.Count == 0)
            return;
        object? focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        int index = stops.FindIndex(control => ReferenceEquals(control, focused));
        bool reverse = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        int next = index < 0 ? (reverse ? stops.Count - 1 : 0)
            : (index + (reverse ? -1 : 1) + stops.Count) % stops.Count;
        e.Handled = true;
        // A visible child inside a collapsed parent (e.g. the empty-state prompt
        // chips) cannot take focus. Keep looking instead of trapping Tab there.
        for (int remaining = stops.Count; remaining > 0; remaining--)
        {
            if (stops[next].IsLoaded && stops[next].Focus(FocusState.Keyboard)) break;
            next = (next + (reverse ? -1 : 1) + stops.Count) % stops.Count;
        }
    }

    // Timeline, code copy and action buttons follow their message in tab order.
    private IEnumerable<ButtonBase> ActivityButtons => TranscriptButtons(MessagesPanel).Concat(TranscriptButtons(TurnActions));

    private static IEnumerable<ButtonBase> TranscriptButtons(Panel panel)
    {
        foreach (var child in panel.Children)
        {
            if (child.Visibility != Visibility.Visible) continue;
            if (child is ButtonBase button) yield return button;
            if (child is Panel nested)
                foreach (var item in TranscriptButtons(nested)) yield return item;
        }
    }

    private List<Control> GetDrawerFocusStops()
    {
        if (NeedsAcknowledgement) return [OpenSettingsButton, CloseButton, AcceptNoticeButton];
        if (IsConversationSessionsOpen && !_sessionsBeside) return _sessionStops;
        var chat = new Control[]
        {
            ConversationSessionsButton, OpenSettingsButton, CloseButton,
            ModerationConnectionButton, ModerationSwitchCustomButton,
            ModerationCloseButton, ResumeErrorDiagnoseButton, InlineStatusActionButton,
            QuickPrompt1, QuickPrompt2, QuickPrompt3, QuickPrompt4, ScrollToBottomButton,
            ComposerReasoningButton, AttachButton, MemeButton, InputBox, SendOrStopButton, ComposerQuotaButton
        }.Concat(ActivityButtons).Concat(AttachmentItems.Children.OfType<Button>());
        var stops = IsConversationSessionsOpen ? _sessionStops.Concat(chat) : chat;
        return stops.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled && control.IsTabStop).ToList();
    }

    private void DeferFocus(Control control)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_isOpen && !_isClosing && control.Visibility == Visibility.Visible)
                control.Focus(FocusState.Programmatic);
        });
    }

    private void AnimateMessageEntry(FrameworkElement border)
    {
        if (_reduceMotion)
            return;
        border.Opacity = 0;
        var fade = new DoubleAnimation
        {
            From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(150),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, border);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Begin();
    }

    private async Task FadeAndClearMessagesAsync()
    {
        if (!_reduceMotion && MessagesPanel.Children.Count > 0)
        {
            var storyboard = new Storyboard();
            var fade = new DoubleAnimation
            {
                To = 0, Duration = TimeSpan.FromMilliseconds(110),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            Storyboard.SetTarget(fade, MessagesPanel);
            Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            storyboard.Completed += (_, _) => completed.TrySetResult();
            storyboard.Begin();
            await completed.Task.ConfigureAwait(true);
            // HoldEnd would keep the entire conversation transparent after a session switch.
            storyboard.Stop();
        }
        MessagesPanel.Children.Clear();
        MessagesPanel.Opacity = 1;
    }

    private string GetUnlimitedBadge(AiQuotaStatus quota) => quota.ExemptReason?.ToLowerInvariant() switch
    {
        "cocreator" => T("aiCoCreator", "共创不限额"),
        "owner" => T("aiOwner", "站长不限额"),
        "admin" => T("aiAdmin", "管理员不限额"),
        _ => T("aiUnlimited", "不限额")
    };

    private void SetStreamingState(bool streaming)
    {
        _isStreaming = streaming;
        if (IsConversationSessionsOpen) UpdateMemoryButton();
        UpdateAttachmentButton();
        UpdateComposerStatus();
        UpdateLocalUndoButtonState();
        SendOrStopIcon.Glyph = streaming ? "\uE71A" : "\uE724";
        ToolTipService.SetToolTip(SendOrStopButton, streaming ? T("aiStop", "停止生成") : T("aiSend", "发送"));
        AutomationProperties.SetName(SendOrStopButton, streaming ? T("aiStop", "停止生成") : T("aiSend", "发送"));
    }

    private void CancelActiveTurn()
    {
        _skillPreparation?.Cancel();
        if (_turnCts is not null)
        {
            try { _turnCts.Cancel(); } catch { }
        }
    }

    private AiTranscriptFollow _transcriptFollow = new();

    private void ScrollToBottom()
    {
        var follow = _transcriptFollow;
        if (!follow.Following)
        {
            if (IsLoaded && _isOpen && !_isClosing && ChatScrollViewer.ScrollableHeight - ChatScrollViewer.VerticalOffset > 24)
                SetScrollToBottomVisible(true);
            return;
        }
        if (follow.ScrollQueued) return;
        if (!_isOpen || _isClosing)
        {
            _scrollOnOpen = true;
            return;
        }
        follow.ScrollQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            follow.ScrollQueued = false;
            if (follow != _transcriptFollow || !follow.Following || !IsLoaded || !_isOpen || _isClosing) return;
            ChatScrollViewer.ChangeView(null, ChatScrollViewer.ScrollableHeight, null, disableAnimation: true);
        });
    }

    private void ScrollToBottomButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "select");
        _transcriptFollow = new();
        SetScrollToBottomVisible(false);
        ChatScrollViewer.ChangeView(null, ChatScrollViewer.ScrollableHeight, null, disableAnimation: _reduceMotion);
    }

    private void SetScrollToBottomVisible(bool show, bool immediate = false)
    {
        bool currentlyVisible = ScrollToBottomButton.Visibility == Visibility.Visible && ScrollToBottomButton.IsHitTestVisible;
        if (!immediate && currentlyVisible == show) return;
        _scrollButtonFade?.Stop();
        _scrollButtonFade = null;
        ScrollToBottomButton.IsHitTestVisible = show;
        if (immediate || _reduceMotion || !_isOpen)
        {
            ScrollToBottomButton.Opacity = show ? 1 : 0;
            ScrollToBottomButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (show)
        {
            ScrollToBottomButton.Opacity = 0;
            ScrollToBottomButton.Visibility = Visibility.Visible;
        }
        var fade = new DoubleAnimation
        {
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 160 : 120),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(fade, ScrollToBottomButton);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var sb = new Storyboard { Children = { fade } };
        _scrollButtonFade = sb;
        sb.Completed += (_, _) =>
        {
            if (_scrollButtonFade != sb) return;
            _scrollButtonFade = null;
            if (!show) ScrollToBottomButton.Visibility = Visibility.Collapsed;
        };
        sb.Begin();
    }

    private void SetBrush(string key, Brush source)
    {
        if (Resources[key] is SolidColorBrush target && source is SolidColorBrush src)
            target.Color = src.Color;
    }
}
