using System.Text;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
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

    private readonly AiChatOrchestrator _orchestrator = new();
    private readonly LauncherOverlayBlur _overlayBlur;
    private LauncherAiSettings _settings = LauncherAiSettings.Defaults;
    private AiQuotaStatus? _lastQuota;
    private Func<string, string> _text = static key => key;

    private bool _isOpen;
    private bool _isClosing;
    private bool _isStreaming;
    private string _activityLanguage = "zh-CN";
    private readonly DispatcherQueueTimer _activityTimer;
    private int _tailFrame;
    private int _activityCopyIndex;
    private int _activityTicks;
    private string _activityPhase = "thinking";
    private bool _activityActive;
    private Storyboard? _activityStoryboard;
    private int _activityAnimationGeneration;
    private bool _suppressActivityTerminal;
    private bool _reduceMotion;
    private bool _highContrast;
    private AppearanceMotionEffects _motionEffects = AppearanceMotionEffects.Full;
    private SolidColorBrush? _paneSpeedTint;
    private Storyboard? _activeStoryboard;
    private int _animationGeneration;
    private Control? _returnFocus;
    private bool _restoreFocusOnDismiss = true;
    private readonly List<AiComposerAttachment> _pendingAttachments = [];
    private CancellationTokenSource? _turnCts;
    private string _statusActionKind = "settings";
    private AiErrorContext? _pendingErrorContext;
    private Border? _officialDisclosureMessage;
    private TextBlock? _officialDisclosureText;
    private bool _hasConversationMessages;
    private bool _isResettingConversation;
    private int _conversationGeneration;
    private int _quotaGeneration;
    private bool _isPreparingSkills;
    private EventHandler<LauncherAiSettings>? _settingsChangedHandler;
    private AiServiceMode _conversationMode = LauncherAiSettings.Defaults.Mode;
    private TaskCompletionSource? _activeTurnCompletion;


    internal event EventHandler? Dismissed;
    internal event EventHandler? OpenAiSettingsRequested;
    internal event EventHandler? OpenAccountSettingsRequested;
    internal event EventHandler<string>? SoundRequested;

    internal bool IsOpen => _isOpen;

    public AiChatDrawerPane()
    {
        InitializeComponent();
        _overlayBlur = new LauncherOverlayBlur(HomeBlur, BlurTint, "AI");
        HomeBlur.Unloaded += (_, _) => _overlayBlur.Release();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Collapsed)
                _overlayBlur.Release();
            else
                ApplySurfaceTint();
        });
        InitializeConversationSessions(ConversationSessionsButton);
        InitializeComposerStatus();
        _orchestrator.FileApproval = RequestFileApprovalAsync;
        SizeChanged += (_, _) => UpdateAdaptiveWidth();
        UpdateAdaptiveWidth();
        PaneTranslation.X = _paneWidth;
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
            UnsubscribeSettingsChanged();
            StopActivity();
            ++_animationGeneration;
            _activeStoryboard?.Stop();
            _activeStoryboard = null;
            _overlayBlur.Release();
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
                (_settings.AllowLauncherTools && !updated.AllowLauncherTools) ||
                (_settings.AllowWebsiteMcp && !updated.AllowWebsiteMcp))
                CancelActiveTurn();
            bool modeChanged = _settings.Mode != updated.Mode;
            _settings = updated;
            if (modeChanged)
            {
                ++_quotaGeneration;
                _lastQuota = null;
                _ = RefreshComposerMemeCatalogAsync();
            }
            UpdateHeaderBadges();
            if (conversationScopeChanged) _ = ResetConversationAsync();
        });
    }

    internal void BindProtocolDispatch(Action<LauncherProtocolRequest> dispatch)
    {
        _orchestrator.LocalProtocolDispatch = req => DispatcherQueue.TryEnqueue(() => dispatch(req));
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

        WelcomeTitleText.Text = T("aiDrawerWelcomeTitle", "Launcher VI AI 助手");
        WelcomeSubtitleText.Text = T("aiDrawerWelcomeSubtitle", "可直接诊断启动报错、检查着色器缓存、调整启动器设置或查询官网公开资料。");
        QuickPrompt1.Content = T("aiQuickPromptDiagnose", "诊断启动报错/掉帧");
        QuickPrompt2.Content = T("aiQuickPromptSettings", "查看当前启动器配置");
        QuickPrompt3.Content = T("aiQuickPromptShaders", "检查着色器缓存");
        QuickPrompt4.Content = T("aiQuickPromptDirs", "打开目录设置页");
        InputBox.PlaceholderText = T("aiDrawerInputPlaceholder", "输入问题…（Enter 发送，Shift+Enter 换行）");
        ToolTipService.SetToolTip(NewChatButton, T("aiDrawerNewChat", "新对话"));
        ToolTipService.SetToolTip(OpenSettingsButton, T("aiDrawerSettings", "AI 设置"));
        ToolTipService.SetToolTip(CloseButton, T("close", "关闭"));
        AutomationProperties.SetName(NewChatButton, T("aiDrawerNewChat", "新对话"));
        AutomationProperties.SetName(OpenSettingsButton, T("aiDrawerSettings", "AI 设置"));
        AutomationProperties.SetName(CloseButton, T("close", "关闭"));
        AutomationProperties.SetName(InputBox, T("aiInput", "向 AI 助手提问"));
        AttachButton.Content = new FontIcon { Glyph = "\uE710", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") };
        AutomationProperties.SetName(AttachButton, T("aiAttach", "添加文件"));
        UpdateAttachmentButton();
        AutomationProperties.SetName(SendOrStopButton, T("aiSend", "发送"));
        PendingErrorInfoBar.Title = T("aiPendingTitle", "有一条报错待诊断");
        ResumeErrorDiagnoseButton.Content = T("aiResume", "继续诊断报错");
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
        _highContrast = highContrast;
        SetBrush("AiSurfaceBrush", surface);
        SetBrush("AiCardBrush", surface);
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
        PaneAcrylic.TintColor = surfaceColor;
        PaneAcrylic.TintOpacity = highContrast ? 1.0 : (isDark ? 0.86 : 0.84);
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1.0 : (isDark ? 0.90 : 0.94);
        PaneAcrylic.FallbackColor = surfaceColor;
        ApplySurfaceTint();
    }

    internal void SetMotionEffects(AppearanceMotionEffects effects)
    {
        _motionEffects = effects;
        ApplySurfaceTint();
    }

    internal void SetReduceMotion(bool reduceMotion) => _reduceMotion = reduceMotion;

    internal void ApplyCornerStyle(bool rounded)
    {
        PaneSurface.CornerRadius = rounded ? new CornerRadius(12, 0, 0, 12) : new CornerRadius(0);
        var ctrl = new CornerRadius(rounded ? 8 : 0);
        InputBox.CornerRadius = ctrl;
        SendOrStopButton.CornerRadius = ctrl;
        foreach (var chip in new[] { QuickPrompt1, QuickPrompt2, QuickPrompt3, QuickPrompt4 })
            chip.CornerRadius = ctrl;
    }

    internal void Open(Control returnFocus, bool reduceMotion)
    {
        _returnFocus = returnFocus;
        _reduceMotion = reduceMotion || !new UISettings().AnimationsEnabled;
        _settings = LauncherAiSettingsStore.Load();
        UpdateHeaderBadges();
        if (_settings.Mode == AiServiceMode.Official) _ = RefreshComposerMemeCatalogAsync();
        else _ = RefreshComposerMemeCatalogAsync();

        if (_isOpen && !_isClosing)
        {
            InputBox.Focus(FocusState.Programmatic);
            return;
        }

        _isOpen = true;
        _isClosing = false;
        Visibility = Visibility.Visible;
        ApplySurfaceTint();
        if (_activeConversationScope != ConversationScope(_settings))
            _ = ResetConversationAsync();
        UpdateAdaptiveWidth();
        AnimateDrawer(show: true);
        DeferFocus(InputBox);
        if (_settings.Mode == AiServiceMode.Official)
            _ = RefreshHeaderQuotaAsync();
        UpdatePendingErrorBanner();
        if (ConversationScopeChanged(_settings)) _ = ResetConversationAsync();
    }

    internal async Task OpenWithErrorContextAsync(AiErrorContext context, Control returnFocus, bool reduceMotion)
    {
        Open(returnFocus, reduceMotion);
        _settings = LauncherAiSettingsStore.Load();
        UpdateHeaderBadges();

        bool ready;
        if (_settings.Mode == AiServiceMode.Custom)
        {
            ready = !string.IsNullOrWhiteSpace(_settings.CustomBaseUrl) && !string.IsNullOrWhiteSpace(_settings.CustomModel);
        }
        else
        {
            ready = AiOfficialAccessPolicy.CanSendOfficialRequest(LauncherAuth.IsSignedIn, _lastQuota);
        }

        if (!ready)
        {
            _pendingErrorContext = context;
            UpdatePendingErrorBanner();
            if (_settings.Mode == AiServiceMode.Official && AiOfficialAccessPolicy.IsOfficialModelLocked(LauncherAuth.IsSignedIn))
                ShowErrorInfoBar("auth_required", T("aiQuotaLoginRequired", "请先登录启动器账号解锁官方模型，或切换自定义 API 后点击下方「继续诊断刚才的报错」。"), null);
            else if (_settings.Mode == AiServiceMode.Custom)
                ShowErrorInfoBar("missing_model", T("aiSetupRequired", "请先配置自定义 API，再继续诊断。"), null);
            return;
        }

        _pendingErrorContext = null;
        PendingErrorInfoBar.IsOpen = false;
        CancelActiveTurn();
        await ResetConversationAsync().ConfigureAwait(true);
        InputBox.Text = AiErrorContextFormatter.FormatDiagnosticPrompt(context);
        await SendCurrentInputAsync(persistConversation: false).ConfigureAwait(true);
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
            _ = OpenWithErrorContextAsync(ctx, _returnFocus ?? this, _reduceMotion);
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
        if (_officialConversationUid != uid)
        {
            _officialConversationUid = uid;
            ++_quotaGeneration;
            _lastQuota = null;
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
        CancelPendingFileApproval();
        CloseConversationSessionsFlyout();
        AnimateDrawer(show: false);
    }

    private void UpdateAdaptiveWidth()
    {
        double avail = ActualWidth;
        _paneWidth = avail > 0 ? Math.Clamp(avail - 28, 320, 420) : DefaultPaneWidth;
        PaneSurface.Width = _paneWidth;
        if (!_isOpen)
            PaneTranslation.X = _paneWidth;
    }

    private void ApplySurfaceTint()
    {
        bool useAcrylic = !_highContrast && _motionEffects == AppearanceMotionEffects.Full;
        _overlayBlur.Update(useAcrylic && Visibility == Visibility.Visible, PaneAcrylic.TintColor);
        if (useAcrylic)
        {
            if (!ReferenceEquals(PaneSurface.Background, PaneAcrylic))
                PaneSurface.Background = PaneAcrylic;
            return;
        }
        _paneSpeedTint ??= new SolidColorBrush();
        _paneSpeedTint.Color = LauncherPalette.OpaqueSpeedTint(PaneAcrylic);
        if (!ReferenceEquals(PaneSurface.Background, _paneSpeedTint))
            PaneSurface.Background = _paneSpeedTint;
    }

    private void AnimateDrawer(bool show)
    {
        int gen = ++_animationGeneration;
        _activeStoryboard?.Stop();
        _activeStoryboard = null;

        if (_reduceMotion)
        {
            OverlayRoot.Opacity = show ? 1 : 0;
            BlurTint.Opacity = show ? 1 : 0;
            PaneTranslation.X = show ? 0 : _paneWidth;
            FinishDrawerAnimation(show, gen);
            return;
        }

        var sb = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 180 : 140),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(fade, OverlayRoot);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);
        var tintFade = new DoubleAnimation
        {
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 180 : 140),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(tintFade, BlurTint);
        Storyboard.SetTargetProperty(tintFade, "Opacity");
        sb.Children.Add(tintFade);

        var slide = new DoubleAnimation
        {
            To = show ? 0 : _paneWidth,
            Duration = TimeSpan.FromMilliseconds(show ? 220 : 170),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(slide, PaneTranslation);
        Storyboard.SetTargetProperty(slide, "X");
        sb.Children.Add(slide);

        sb.Completed += (_, _) =>
        {
            if (gen == _animationGeneration)
                FinishDrawerAnimation(show, gen);
        };
        _activeStoryboard = sb;
        sb.Begin();
    }

    private void FinishDrawerAnimation(bool show, int gen)
    {
        if (gen != _animationGeneration)
            return;
        _activeStoryboard = null;
        if (!show)
        {
            _isOpen = false;
            _isClosing = false;
            Visibility = Visibility.Collapsed;
            Dismissed?.Invoke(this, EventArgs.Empty);
            if (_restoreFocusOnDismiss)
                _returnFocus?.Focus(FocusState.Programmatic);
            _restoreFocusOnDismiss = true;
        }
    }

    private async Task RefreshHeaderQuotaAsync()
    {
        int generation = ++_quotaGeneration;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var q = await AiProtocolClient.GetOfficialQuotaAsync(cts.Token).ConfigureAwait(true);
            if (generation != _quotaGeneration || _settings.Mode != AiServiceMode.Official) return;
            _lastQuota = q;
            UpdateHeaderBadges();
            if (q.Silenced || string.Equals(q.ErrorCode, "ai_abuse_silenced", StringComparison.Ordinal))
                ShowErrorInfoBar("ai_abuse_silenced", q.ErrorMessage ?? T("aiMuteDetails", "因重复滥用，官方 AI 已禁言 {0} 天。可切换自定义 API。").Replace("{0}", "3", StringComparison.Ordinal), q);
            else if (q.Banned || string.Equals(q.ErrorCode, "ai_quota_abuse_banned", StringComparison.Ordinal))
                ShowErrorInfoBar("ai_quota_abuse_banned", q.ErrorMessage ?? T("aiQuotaBannedTitle", "官方 AI 已暂时停用"), q);
            else if (string.Equals(q.ErrorCode, "auth_required", StringComparison.Ordinal))
                ShowErrorInfoBar("auth_required", T("aiQuotaLoginRequired", "请先登录启动器账号以使用官方 AI（哦鲸鲸），或切换为自定义 API。"), q);
            else
                InlineStatusInfoBar.IsOpen = false;
        }
        catch
        {
            // Non-fatal background refresh.
        }
    }

    private void UpdateHeaderBadges()
    {
        FullAccessBadge.Visibility = _settings.AllowLauncherTools && _settings.FileAccessMode == LauncherVI.Mcp.McpFileAccessMode.FullAccess
            ? Visibility.Visible : Visibility.Collapsed;
        var accessWarning = T("aiFileFull", "完全放行");
        ToolTipService.SetToolTip(FullAccessBadge, accessWarning);
        AutomationProperties.SetName(FullAccessBadge, accessWarning);
        SynchronizeOfficialDisclosure();
        UpdateAttachmentButton();
        UpdateComposerStatus();
        if (_settings.Mode == AiServiceMode.Official)
        {
            bool locked = AiOfficialAccessPolicy.IsOfficialModelLocked(LauncherAuth.IsSignedIn);
            string persona = _lastQuota?.PersonaName is { Length: > 0 } p ? p : T("aiPersonaDefault", "哦鲸鲸");
            if (locked)
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaLockedBadge", "🔒 {0} · 官方 AI（登录后解锁）"), persona);
                QuotaBadgeText.Text = T("aiQuotaLoginRequired", "请先登录启动器账号解锁官方模型，或切换自定义 API");
                QuotaBadgeText.Visibility = Visibility.Visible;
                InputBox.IsEnabled = false;
                SendOrStopButton.IsEnabled = false;
                return;
            }

            bool blockedByModeration = _lastQuota is { Silenced: true } or { Banned: true };
            InputBox.IsEnabled = !blockedByModeration;
            SendOrStopButton.IsEnabled = !blockedByModeration;
            if (_lastQuota is { Silenced: true })
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaSilencedBadge", "🔇 {0} · 已自动静默"), persona);
                string until = string.IsNullOrWhiteSpace(_lastQuota.SilencedUntil) ? T("aiQuotaThreeDays", "3 天后") : _lastQuota.SilencedUntil;
                QuotaBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaSilencedUntil", "自动静默至 {0} · 可切换自定义 API"), until);
                QuotaBadgeText.Visibility = Visibility.Visible;
            }
            else if (_lastQuota is { Ok: true, IsUnlimited: true })
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, T("aiQuotaPersonaBadge", "{0} · {1}"), persona, GetUnlimitedBadge(_lastQuota));
                QuotaBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaUnlimitedUsage", "今日已用 {0:N0} tokens · {1}"), _lastQuota.UsedTokens, GetUnlimitedBadge(_lastQuota));
                QuotaBadgeText.Visibility = Visibility.Visible;
            }
            else if (_lastQuota is { Ok: true })
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaOfficialBadge", "{0} · 官方 AI"), persona);
                QuotaBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaRemaining", "今日剩余 {0:N0} / {1:N0} tokens"), _lastQuota.RemainingTokens, _lastQuota.DailyTokenLimit);
                QuotaBadgeText.Visibility = Visibility.Visible;
            }
            else if (_lastQuota is { Banned: true })
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaPausedBadge", "{0} · 官方 AI（已暂停）"), persona);
                QuotaBadgeText.Text = T("aiQuotaPaused", "官方 AI 已暂停 · 可切换自定义 API");
                QuotaBadgeText.Visibility = Visibility.Visible;
            }
            else
            {
                ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiQuotaOfficialBadge", "{0} · 官方 AI"), persona);
                QuotaBadgeText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            InputBox.IsEnabled = true;
            SendOrStopButton.IsEnabled = true;
            string model = string.IsNullOrWhiteSpace(_settings.CustomModel) ? T("aiQuotaNoModelText", "未配置模型") : _settings.CustomModel;
            ModeBadgeText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                T("aiQuotaCustomBadge", "自定义 AI · {0}"), model);
            QuotaBadgeText.Text = $"{_settings.CustomProtocol} · {T("aiQuotaCustomUnlimited", "BYOK 无官方限额")}";
            QuotaBadgeText.Visibility = Visibility.Visible;
        }
    }

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    private void OpenSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _restoreFocusOnDismiss = false;
        Dismiss();
        OpenAiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void InlineStatusActionButton_Click(object sender, RoutedEventArgs e)
    {
        _restoreFocusOnDismiss = false;
        Dismiss();
        if (_statusActionKind == "account")
            OpenAccountSettingsRequested?.Invoke(this, EventArgs.Empty);
        else
            OpenAiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void NewChatButton_Click(object sender, RoutedEventArgs e)
    {
        await ResetConversationAsync().ConfigureAwait(true);
    }

    private async Task ResetConversationAsync(AiChatSession? session = null)
    {
        if (_isResettingConversation) return;
        _isResettingConversation = true;
        ++_conversationGeneration;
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
            var restored = ActivateConversationSession(session);
            _officialDisclosureMessage = null;
            _officialDisclosureText = null;
            _hasConversationMessages = restored.Count != 0;
            _conversationMode = _settings.Mode;
            EmptyStatePanel.Visibility = _hasConversationMessages ? Visibility.Collapsed : Visibility.Visible;
            InlineStatusInfoBar.IsOpen = false;
            SynchronizeOfficialDisclosure();
            if (_hasConversationMessages)
            {
                MessagesPanel.Visibility = Visibility.Visible;
                AiOfficialMemeCatalog memes = await LoadMemeCatalogAsync(_conversationMode, CancellationToken.None);
                foreach (var message in restored)
                {
                    if (message.Role == "user") AppendUserBubble(message.Content);
                    else
                    {
                        var (reply, _, actions) = AppendAssistantBubblePlaceholder();
                        var memeReply = memes.ParseAssistantReply(_conversationMode, message.Content);
                        reply.Text = CleanAssistantTextAndRenderActions(memeReply.Text, actions);
                        await RenderOfficialMemesAsync(memeReply.Memes, actions, _conversationGeneration, CancellationToken.None);
                    }
                }
            }
            ChatScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        }
        finally
        {
            _isResettingConversation = false;
            NewChatButton.IsEnabled = true;
        }
    }

    private void SynchronizeOfficialDisclosure()
    {
        if (_settings.Mode != AiServiceMode.Official)
        {
            if (_officialDisclosureMessage is not null)
                MessagesPanel.Children.Remove(_officialDisclosureMessage);
            _officialDisclosureMessage = null;
            _officialDisclosureText = null;
            if (!_hasConversationMessages) MessagesPanel.Visibility = Visibility.Collapsed;
            return;
        }
        if (_officialDisclosureMessage is null)
        {
            _officialDisclosureText = new TextBlock
            {
                FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = (Brush)Resources["AiMutedBrush"]
            };
            _officialDisclosureMessage = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)Resources["AiLineBrush"],
                Background = (Brush)Resources["AiCardBrush"],
                Child = _officialDisclosureText
            };
            AutomationProperties.SetAutomationId(_officialDisclosureMessage, "AiOfficialDisclosureMessage");
            MessagesPanel.Children.Insert(0, _officialDisclosureMessage);
            AnimateMessageEntry(_officialDisclosureMessage);
        }
        _officialDisclosureText!.Text = T("aiOfficialConversationNotice", AiOfficialDisclosureCopy.ConversationNotice);
        AutomationProperties.SetName(_officialDisclosureMessage, T("aiDisclosureTitle", "官方 AI 使用与审核说明"));
        MessagesPanel.Visibility = Visibility.Visible;
    }

    private void QuickPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Content is string prompt && !string.IsNullOrWhiteSpace(prompt))
        {
            InputBox.Text = prompt;
            _ = SendCurrentInputAsync();
        }
    }

    private async void AttachButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.Mode == AiServiceMode.Official)
        {
            ShowErrorInfoBar("attachments_custom_only", T("aiAttachmentsOfficialOnly", "官方 AI 当前只接受文字。请切换到自定义 API 后添加图片或文件。"), null);
            return;
        }
        if (XamlRoot is not { } || _isStreaming) return;
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        foreach (var ext in new[] { ".txt", ".md", ".json", ".log", ".png", ".jpg", ".jpeg", ".gif", ".webp" }) picker.FileTypeFilter.Add(ext);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.MainWindowHandle());
        int generation = _conversationGeneration;
        try
        {
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;
            if (files.Count > AiComposerAttachments.MaxFiles) throw new InvalidDataException();
            var picked = new List<AiComposerAttachment>();
            foreach (var file in files.Take(5)) picked.Add(await AiComposerAttachments.LoadPickedFileAsync(file.Path));
            AiComposerAttachments.ValidateBatch(picked, supportsImages: true);
            if (generation != _conversationGeneration || _settings.Mode != AiServiceMode.Custom || !_isOpen || _isStreaming) return;
            _pendingAttachments.Clear();
            _pendingAttachments.AddRange(picked);
            UpdateAttachmentButton();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        { ShowErrorInfoBar("attachment_invalid", T("aiAttachmentInvalid", "无法添加所选文件。"), null); }
    }

    private void ClearComposerAttachments()
    {
        _pendingAttachments.Clear();
        UpdateAttachmentButton();
    }

    private void UpdateAttachmentButton()
    {
        bool supported = _settings.Mode == AiServiceMode.Custom;
        AttachButton.IsEnabled = supported && !_isStreaming;
        AttachmentItems.Items.Clear();
        foreach (var item in _pendingAttachments)
        {
            var chip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            chip.Children.Add(new FontIcon { Glyph = item.IsImage ? "\uEB9F" : "\uE8A5", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11 });
            chip.Children.Add(new TextBlock { Text = item.FileName, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170, FontSize = 11 });
            AttachmentItems.Items.Add(new Border { Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(8), Background = (Brush)Resources["AiSurfaceBrush"], Child = chip });
        }
        AttachmentItems.Visibility = _pendingAttachments.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var label = !supported
            ? T("aiAttachmentsOfficialOnly", "官方 AI 当前只接受文字。请切换到自定义 API 后添加图片或文件。")
            : _pendingAttachments.Count == 0 ? T("aiAttach", "添加文件")
            : string.Format(System.Globalization.CultureInfo.CurrentCulture, T("aiAttachmentsReady", "已添加 {0} 个文件，发送后清除。"), _pendingAttachments.Count);
        AutomationProperties.SetName(AttachButton, label);
        ToolTipService.SetToolTip(AttachButton, label);
        AttachButton.Content = new FontIcon { Glyph = _pendingAttachments.Count == 0 ? "\uE710" : "\uE723", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") };
    }

    private void InputBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            bool shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(CoreVirtualKeyStates.Down);
            if (!shiftDown)
            {
                e.Handled = true;
                if (!_isStreaming)
                    _ = SendCurrentInputAsync();
            }
        }
    }

    private void SendOrStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming)
        {
            CancelActiveTurn();
            return;
        }
        _ = SendCurrentInputAsync();
    }

    private async Task SendCurrentInputAsync(bool persistConversation = true)
    {
        string text = InputBox.Text.Trim();
        if (_settings.Mode == AiServiceMode.Custom && text.Length == 0 && _pendingAttachments.Count != 0)
            text = T("aiAttachmentsOnlyPrompt", "请查看我附加的文件并协助处理。");
        if (text.Length == 0 || _isStreaming || _isPreparingSkills || _isResettingConversation)
            return;

        _settings = LauncherAiSettingsStore.Load();
        UpdateAttachmentButton();
        if (ConversationScopeChanged(_settings) || _conversationMode != _settings.Mode)
            await ResetConversationAsync().ConfigureAwait(true);
        UpdateHeaderBadges();
        if (_settings.Mode == AiServiceMode.Official &&
            AiOfficialAccessPolicy.IsOfficialModelLocked(LauncherAuth.IsSignedIn))
        {
            ShowErrorInfoBar("auth_required", T("aiQuotaLoginRequired", "请先登录启动器账号解锁官方模型（哦鲸鲸），或切换为自定义 API。"), null);
            return;
        }
        InlineStatusInfoBar.IsOpen = false;
        if (!_skillsCheckedForConversation)
        {
            int preparationGeneration = _conversationGeneration;
            string preparationScope = _activeConversationScope;
            AiServiceMode preparationMode = _settings.Mode;
            _isPreparingSkills = true;
            SendOrStopButton.IsEnabled = false;
            try
            {
                await EnsureOfficialSkillsFreshAsync(CancellationToken.None).ConfigureAwait(true);
            }
            finally
            {
                _isPreparingSkills = false;
                if (!_isStreaming) SendOrStopButton.IsEnabled = true;
            }
            if (preparationGeneration != _conversationGeneration || preparationScope != _activeConversationScope ||
                preparationMode != _settings.Mode || ConversationScopeChanged(LauncherAiSettingsStore.Load()))
                return;
        }

        InputBox.Text = string.Empty;
        var turnAttachments = _settings.Mode == AiServiceMode.Custom ? _pendingAttachments.ToArray() : [];
        ClearComposerAttachments();
        EmptyStatePanel.Visibility = Visibility.Collapsed;
        MessagesPanel.Visibility = Visibility.Visible;

        // Insert synchronously before the first user message, including error-diagnosis entry points.
        SynchronizeOfficialDisclosure();
        _hasConversationMessages = true;
        string transcriptText = turnAttachments.Length == 0 ? text : text + Environment.NewLine + string.Join(Environment.NewLine, turnAttachments.Select(file => "[" + file.FileName + "]"));
        AppendUserBubble(transcriptText);
        var (assistantBubbleText, toolStack, actionStack) = AppendAssistantBubblePlaceholder();
        int turnStart = _orchestrator.History.Count;
        var turnMode = _settings.Mode;
        var turnSettings = _settings;
        var reasoning = _lastQuota?.SupportsReasoningEffort == true ? _reasoningEffort : null;
        _suppressActivityTerminal = false;
        StartActivity("thinking");
        var streamedBuffer = new StringBuilder();
        var toolRows = new Dictionary<string, (FontIcon Icon, TextBlock Text)>(StringComparer.Ordinal);

        int turnGeneration = _conversationGeneration;
        SetStreamingState(true);
        _activeTurnCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _turnCts = new CancellationTokenSource();
        var ct = _turnCts.Token;

        try
        {
            var callbacks = new AiTurnCallbacks
            {
                OnUsage = (prompt, speed) => DispatcherQueue.TryEnqueue(() =>
                {
                    if (turnGeneration != _conversationGeneration) return;
                    if (prompt is >= 0) _promptTokens = prompt;
                    if (speed is >= 0) _outputSpeed = speed;
                    UpdateComposerStatus();
                }),
                OnTextDelta = chunk => DispatcherQueue.TryEnqueue(() =>
                {
                    if (turnGeneration != _conversationGeneration) return;
                    streamedBuffer.Append(chunk);
                    string visible = streamedBuffer.ToString();
                    int metadata = visible.IndexOf("[[launcher-actions]]", StringComparison.Ordinal);
                    assistantBubbleText.Text = metadata < 0 ? visible : visible[..metadata].TrimEnd();
                    if (_activityActive)
                    {
                        StopActivity();
                        ShowActivityTerminal("writing");
                    }
                    ScrollToBottom();
                }),
                OnToolUpdate = update => DispatcherQueue.TryEnqueue(() =>
                {
                    if (turnGeneration != _conversationGeneration) return;
                    if (!update.IsCompleted)
                        StartActivity(update.ToolName.Contains("skill", StringComparison.OrdinalIgnoreCase) ? "skill" : "tool");
                    else
                        StartActivity("thinking");
                    if (!toolRows.TryGetValue(update.CallId, out var row))
                    {
                        row = (new FontIcon
                        {
                            Glyph = "\uE756", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                            FontSize = 14, Foreground = (Brush)Resources["AiMutedBrush"], VerticalAlignment = VerticalAlignment.Top
                        }, new TextBlock
                        {
                            FontSize = 12, Foreground = (Brush)Resources["AiMutedBrush"],
                            TextWrapping = TextWrapping.Wrap
                        });
                        var line = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 4, 0, 4) };
                        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        Grid.SetColumn(row.Text, 1);
                        line.Children.Add(row.Icon);
                        line.Children.Add(row.Text);
                        toolStack.Visibility = Visibility.Visible;
                        toolStack.Children.Add(line);
                        AnimateMessageEntry(line);
                        toolRows.Add(update.CallId, row);
                    }
                    row.Icon.Glyph = !update.IsCompleted ? "\uE756" : update.Ok ? "\uE73E" : "\uE783";
                    bool skill = update.ToolName is "read_local_skill" or "list_local_skills";
                    var stage = update.IsCompleted
                        ? T(update.Ok ? "aiTranscriptToolDone" : "aiTranscriptToolFailed", update.Ok ? "已完成" : "未完成")
                        : ActivityText(skill ? "aiActivitySkill" : "aiActivityTool");
                    row.Text.Text = $"{stage} · {update.ToolName}";
                    ScrollToBottom();
                }),
                OnQuotaUpdated = quota => DispatcherQueue.TryEnqueue(() =>
                {
                    if (turnGeneration != _conversationGeneration) return;
                    _lastQuota = quota;
                    UpdateHeaderBadges();
                }),
                OnModeration = mod => DispatcherQueue.TryEnqueue(() =>
                {
                    if (turnGeneration != _conversationGeneration) return;
                    if (string.Equals(mod.Action, "silence", StringComparison.OrdinalIgnoreCase))
                    {
                        _lastQuota = (_lastQuota ?? new AiQuotaStatus()) with
                        {
                            Silenced = true,
                            SilencedUntil = mod.SilencedUntil,
                            LastAbuseReason = mod.Reason
                        };
                        UpdateHeaderBadges();
                        ShowErrorInfoBar("ai_abuse_silenced",
                            string.IsNullOrWhiteSpace(mod.Message) ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                                T("aiMuteDetails", "因重复滥用，官方 AI 已禁言 {0} 天。可切换自定义 API。"), mod.SilenceDays) : mod.Message,
                            _lastQuota);
                    }
                    else
                    {
                        _statusActionKind = "settings";
                        InlineStatusInfoBar.Severity = InfoBarSeverity.Warning;
                        string reasonPart = string.IsNullOrWhiteSpace(mod.Reason) ? string.Empty : $"{mod.Reason}。";
                        InlineStatusInfoBar.Title = T("aiWarning", "官方 AI 使用警告");
                        InlineStatusInfoBar.Message = string.IsNullOrWhiteSpace(mod.Message)
                            ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                                T("aiWarningText", "再次检测到滥用将禁言 {0} 天。"), mod.SilenceDays) + reasonPart
                            : mod.Message;
                        InlineStatusActionButton.Content = T("aiQuotaSwitchCustom", "去配置自定义 API");
                        InlineStatusInfoBar.IsOpen = true;
                    }
                })
            };

            var memes = await LoadMemeCatalogAsync(turnMode, ct);
            await _orchestrator.SendUserMessageAsync(text, turnSettings, callbacks, ct, turnAttachments, reasoning, memes).ConfigureAwait(true);

            if (turnGeneration != _conversationGeneration) return;
            if (streamedBuffer.Length != 0)
            {
                var reply = memes.ParseAssistantReply(turnMode, streamedBuffer.ToString());
                assistantBubbleText.Text = CleanAssistantTextAndRenderActions(reply.Text, actionStack);
                await RenderOfficialMemesAsync(reply.Memes, actionStack, turnGeneration, ct);
            }
            if (persistConversation) PersistConversationTurn(turnMode, turnStart);
            if (streamedBuffer.Length == 0 && toolStack.Children.Count == 0)
                assistantBubbleText.Text = T("aiEmptyReply", "模型未返回文本。" );
            ShowActivityTerminal("done");
            LiveAnnouncementText.Text = T("aiResponseAvailable", "AI 回复已就绪。");
        }
        catch (OperationCanceledException)
        {
            if (turnGeneration != _conversationGeneration) return;
            ShowActivityTerminal("stopped");
            if (streamedBuffer.Length == 0)
                assistantBubbleText.Text = T("aiStopped", "已停止生成。");
            LiveAnnouncementText.Text = T("aiStopped", "已停止生成。");
        }
        catch (AiApiException apiEx)
        {
            if (turnGeneration != _conversationGeneration) return;
            ShowActivityTerminal("error");
            if (apiEx.QuotaStatus is not null)
            {
                _lastQuota = apiEx.QuotaStatus;
                UpdateHeaderBadges();
            }
            ShowErrorInfoBar(apiEx.ErrorCode, apiEx.Message, apiEx.QuotaStatus);
            if (streamedBuffer.Length == 0)
                assistantBubbleText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiFailure", "请求未完成：{0}"), apiEx.Message);
            LiveAnnouncementText.Text = T("aiRequestError", "AI 请求未完成");
        }
        catch (Exception ex)
        {
            if (turnGeneration != _conversationGeneration) return;
            ShowActivityTerminal("error");
            ShowErrorInfoBar("error", ex.Message, null);
            if (streamedBuffer.Length == 0)
                assistantBubbleText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiFailure", "请求未完成：{0}"), ex.Message);
            LiveAnnouncementText.Text = T("aiRequestError", "AI 请求未完成");
        }
        finally
        {
            SetStreamingState(false);
            _turnCts?.Dispose();
            _turnCts = null;
            _activeTurnCompletion?.TrySetResult();
            _activeTurnCompletion = null;
            if (turnGeneration == _conversationGeneration) ScrollToBottom();
        }
    }

    private void ShowErrorInfoBar(string code, string message, AiQuotaStatus? quota)
    {
        if (code == "auth_required")
        {
            _statusActionKind = "account";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Informational;
            InlineStatusInfoBar.Title = T("aiSignInTitle", "需要登录账号");
            InlineStatusInfoBar.Message = message;
            InlineStatusActionButton.Content = T("aiQuotaLoginAction", "登录账号");
        }
        else if (code == "ai_abuse_silenced")
        {
            _statusActionKind = "settings";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Error;
            InlineStatusInfoBar.Title = T("aiQuotaSilencedTitle", "官方 AI 已自动静默 3 天");
            string until = quota?.SilencedUntil is { Length: > 0 } u ? $"（至 {u}）" : string.Empty;
            InlineStatusInfoBar.Message = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                T("aiSilencedUntilMessage", "{0} {1} 内无法使用官方 AI，可切换自定义 API。"), message, until);
            InlineStatusActionButton.Content = T("aiQuotaSwitchCustom", "去配置自定义 API");
        }
        else if (code == "ai_machine_banned")
        {
            _statusActionKind = "settings";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Error;
            InlineStatusInfoBar.Title = T("aiMachineBan", "此设备无法使用官方 AI");
            InlineStatusInfoBar.Message = message + " " + T("aiBanDetails", "限制仅针对官方 AI，不影响登录或其他功能。可切换自定义 API。");
            InlineStatusActionButton.Content = T("aiQuotaSwitchCustom", "去配置自定义 API");
        }
        else if (code == "ai_ip_banned")
        {
            _statusActionKind = "settings";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Error;
            InlineStatusInfoBar.Title = T("aiIpBan", "此 IP 无法使用官方 AI");
            InlineStatusInfoBar.Message = message + " " + T("aiBanDetails", "限制仅针对官方 AI，不影响登录或其他功能。可切换自定义 API。");
            InlineStatusActionButton.Content = T("aiQuotaSwitchCustom", "去配置自定义 API");
        }
        else if (code == "ai_abuse_banned")
        {
            _statusActionKind = "settings";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Error;
            InlineStatusInfoBar.Title = T("aiAccountBan", "此账号无法使用官方 AI");
            InlineStatusInfoBar.Message = message + " " + T("aiBanDetails", "限制仅针对官方 AI，不影响登录或其他功能。可切换自定义 API。");
            InlineStatusActionButton.Content = T("aiQuotaSwitchCustom", "去配置自定义 API");
        }
        else if (code == "ai_quota_abuse_banned")
        {
            _statusActionKind = "settings";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Error;
            InlineStatusInfoBar.Title = T("aiQuotaBannedTitle", "官方 AI 已暂时停用");
            string until = quota?.BannedUntil is { Length: > 0 } u ? $"（至 {u}）" : string.Empty;
            InlineStatusInfoBar.Message = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                T("aiBannedUntilMessage", "{0} {1} 可切换自定义 API。"), message, until);
            InlineStatusActionButton.Content = T("aiQuotaSwitchCustom", "去配置自定义 API");
        }
        else if (code == "daily_quota_exceeded")
        {
            _statusActionKind = "settings";
            InlineStatusInfoBar.Severity = InfoBarSeverity.Warning;
            InlineStatusInfoBar.Title = T("aiQuotaCap", "今日免费额度已用完");
            InlineStatusInfoBar.Message = message + " " + T("aiQuotaRule", "连续 3 天用完每日额度将暂停官方 AI 7 天。");
            InlineStatusActionButton.Content = T("aiQuotaSwitchCustom", "去配置自定义 API");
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
        var content = TranscriptSection(T("aiTranscriptYou", "你"));
        content.Children.Add(new TextBlock
        {
            Text = text, FontSize = 14, TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true, Foreground = (Brush)Resources["AiTextBrush"]
        });
        MessagesPanel.Children.Add(content);
        AnimateMessageEntry(content);
        ScrollToBottom();
    }

    private (TextBlock Text, StackPanel ToolStack, StackPanel Actions) AppendAssistantBubblePlaceholder()
    {
        var content = TranscriptSection(_settings.Mode == AiServiceMode.Official
            ? T("aiPersonaDefault", "哦鲸鲸") : T("aiTranscriptAssistant", "助手"));
        var toolStack = new StackPanel { Spacing = 2, Visibility = Visibility.Collapsed };
        var text = new TextBlock
        {
            FontSize = 14, TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true, Foreground = (Brush)Resources["AiTextBrush"]
        };
        content.Children.Add(toolStack);
        content.Children.Add(text);
        var actions = new StackPanel { Spacing = 5 };
        content.Children.Add(actions);
        MessagesPanel.Children.Add(content);
        AnimateMessageEntry(content);
        ScrollToBottom();
        return (text, toolStack, actions);
    }

    private StackPanel TranscriptSection(string title)
    {
        var section = new StackPanel { Spacing = 6, Margin = new Thickness(4, 8, 4, 10) };
        section.Children.Add(new Border { Height = 1, Background = (Brush)Resources["AiLineBrush"], Margin = new Thickness(0, 0, 0, 5) });
        section.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Resources["AiMutedBrush"]
        });
        return section;
    }

    private string ActivityText(string key)
    {
        string resourceKey = key + "." + _activityLanguage;
        return Resources.TryGetValue(resourceKey, out object value) && value is string text
            ? text : T("aiThinking", "思考中…");
    }

    private void StartActivity(string phase)
    {
        _activityActive = true;
        _activityPhase = phase;
        _activityCopyIndex = 0;
        _activityTicks = 0;
        _tailFrame = 0;
        bool entering = ActivityRow.Visibility != Visibility.Visible;
        ActivityRow.Visibility = Visibility.Visible;
        if (entering)
            AnimateActivityRow(show: true);
        ActivitySweep.Opacity = !_reduceMotion && !_highContrast ? 1 : 0;
        ActivityLabel.Text = ActivityText(phase switch
        {
            "tool" => "aiActivityTool", "skill" => "aiActivitySkill", _ => "aiActivityThinking"
        });
        ActivityDetail.Text = ActivityText(phase switch
        {
            "tool" => "aiActivityCheck", "skill" => "aiActivitySkill", _ => "aiActivityWaiting"
        });
        AutomationProperties.SetName(ActivityRow, ActivityLabel.Text + "，" + ActivityDetail.Text);
        UpdateActivityMotion();
    }

    private void ShowActivityTerminal(string state)
    {
        if (_suppressActivityTerminal) return;
        _activityActive = false;
        _activityTimer.Stop();
        ActivitySweep.Opacity = 0;
        bool entering = ActivityRow.Visibility != Visibility.Visible;
        ActivityRow.Visibility = Visibility.Visible;
        if (entering)
            AnimateActivityRow(show: true);
        ActivityLabel.Text = ActivityText(state switch
        {
            "done" => "aiActivityDone", "stopped" => "aiActivityStopped",
            "error" => "aiActivityError", _ => "aiActivityWriting"
        });
        ActivityDetail.Text = string.Empty;
        AutomationProperties.SetName(ActivityRow, ActivityLabel.Text);
    }

    private void StopActivity()
    {
        _activityActive = false;
        _activityTimer.Stop();
        ActivitySweep.Opacity = 0;
        if (_reduceMotion || ActivityRow.Visibility != Visibility.Visible)
        {
            ActivityRow.Visibility = Visibility.Collapsed;
            ActivityRow.Opacity = 0;
            ActivityTranslation.Y = 3;
            return;
        }
        AnimateActivityRow(show: false);
    }

    private void AnimateActivityRow(bool show)
    {
        int generation = ++_activityAnimationGeneration;
        _activityStoryboard?.Stop();
        _activityStoryboard = null;
        if (_reduceMotion)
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
        if (_reduceMotion || !_activityActive)
        {
            _activityTimer.Stop();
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
        double sweep = (_activityTicks % 45) / 44d;
        SweepCenter.Offset = sweep;
        SweepStart.Offset = Math.Max(0, sweep - .18);
        SweepEnd.Offset = Math.Min(1, sweep + .18);
        TailOffset.Y = -(_tailFrame / 6) * 20;
        if (++_activityTicks % 64 != 0)
            return;

        _activityCopyIndex++;
        if (_activityPhase == "thinking")
        {
            string[] copies = ["aiActivityThink1", "aiActivityThink2", "aiActivityThink3", "aiActivityThink4"];
            ActivityDetail.Text = ActivityText(copies[_activityCopyIndex % copies.Length]);
        }
        else
            ActivityDetail.Text = ActivityText(_activityPhase == "skill" ? "aiActivitySkill" : "aiActivityCheck");
        AutomationProperties.SetName(ActivityRow, ActivityLabel.Text + "，" + ActivityDetail.Text);
    }

    private void Drawer_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsConversationSessionsOpen) return;
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            SoundRequested?.Invoke(this, "back");
            Dismiss();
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
        stops[next].Focus(FocusState.Keyboard);
    }

    private List<Control> GetDrawerFocusStops() => new Control[]
    {
        ConversationSessionsButton, NewChatButton, OpenSettingsButton, CloseButton,
        ResumeErrorDiagnoseButton, InlineStatusActionButton,
        QuickPrompt1, QuickPrompt2, QuickPrompt3, QuickPrompt4,
        ComposerModelButton, ComposerReasoningButton, AttachButton, InputBox, SendOrStopButton, ComposerQuotaButton
    }.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled && control.IsTabStop).ToList();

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
        UpdateAttachmentButton();
        UpdateComposerStatus();
        SendOrStopIcon.Glyph = streaming ? "\uE71A" : "\uE724";
        ToolTipService.SetToolTip(SendOrStopButton, streaming ? T("aiStop", "停止生成") : T("aiSend", "发送"));
        AutomationProperties.SetName(SendOrStopButton, streaming ? T("aiStop", "停止生成") : T("aiSend", "发送"));
    }

    private void CancelActiveTurn()
    {
        if (_turnCts is not null)
        {
            try { _turnCts.Cancel(); } catch { }
        }
    }

    private void ScrollToBottom()
    {
        ChatScrollViewer.UpdateLayout();
        ChatScrollViewer.ChangeView(null, ChatScrollViewer.ScrollableHeight, null, disableAnimation: true);
    }

    private void SetBrush(string key, Brush source)
    {
        if (Resources[key] is SolidColorBrush target && source is SolidColorBrush src)
            target.Color = src.Color;
    }
}
