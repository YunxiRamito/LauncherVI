using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace LauncherVI;

public sealed partial class AiIntegrationPane : UserControl
{
    private LauncherAiSettings _settings = LauncherAiSettings.Defaults;
    private Func<string, string> _text = static key => key;
    private bool _syncing;
    private CancellationTokenSource? _opCts;
    private CancellationTokenSource? _pageLifetime;
    private AiLocalCapabilitiesSnapshot? _lastReloadSnapshot;
    private string _localReloadState = string.Empty;
    private DateTimeOffset? _localReloadCompletedAt;


    internal event EventHandler? AccountLoginRequested;
    internal event EventHandler? OpenConnectionSettingsRequested;
    internal event EventHandler<LauncherAiSettings>? SettingsChanged;

    public AiIntegrationPane()
    {
        InitializeComponent();
        foreach (var control in new Control[] { PresetDeepSeekButton, PresetOpenAiButton, PresetAnthropicButton,
            PresetGeminiButton, PresetOllamaButton, CopyRemotePrimaryButton, CopyRemoteMirrorButton,
            RemoteMcpPrimaryBox, RemoteMcpMirrorBox, SkillsDirBox })
            AutomationProperties.SetAutomationId(control, "Ai" + control.Name);
        RefreshLocalMcpAndSkillsPaths();
        Loaded += (_, _) =>
        {
            if (Visibility == Visibility.Visible) Refresh();
        };
        Unloaded += (_, _) => Deactivate();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility != Visibility.Visible) Deactivate();
        });
    }

    internal void Deactivate()
    {
        var lifetime = _pageLifetime;
        _pageLifetime = null;
        CancelPendingOp();
        if (lifetime is null) return;
        try { lifetime.Cancel(); }
        finally { lifetime.Dispose(); }
        if (_localReloadState == "loading") _localReloadState = "cancelled";
    }

    private bool Current(CancellationToken ct) =>
        !ct.IsCancellationRequested && _pageLifetime is not null && IsLoaded && Visibility == Visibility.Visible;

    internal ComboBox? OpenComboBox => new[] { ProtocolComboBox, ModelComboBox }
        .FirstOrDefault(combo => combo.IsDropDownOpen);

    internal Control[] FocusStops()
    {
        if (!IsLoaded || Visibility != Visibility.Visible) return [];
        List<Control> stops = [OfficialModeRadio, CustomModeRadio];
        if (OfficialPanel.Visibility == Visibility.Visible)
        {
            if (OfficialIpPausedCard.Visibility == Visibility.Visible)
                stops.AddRange([GoConnectionSettingsButton, SwitchToCustomFromPausedButton]);
            if (OfficialAuthInfoBar.IsOpen) stops.Add(GoLoginButton);
            if (OfficialBannedInfoBar.IsOpen) stops.Add(SwitchToCustomFromBanButton);
            stops.Add(RefreshQuotaButton);
        }
        if (CustomPanel.Visibility == Visibility.Visible)
            stops.AddRange([PresetDeepSeekButton, PresetOpenAiButton, PresetAnthropicButton, PresetGeminiButton,
                PresetOllamaButton, ProtocolComboBox, BaseUrlBox, ApiKeyBox, ClearApiKeyButton, ModelComboBox,
                FetchModelsButton, SaveCustomButton, TestConnectionButton]);
        stops.AddRange([ShowQuickButtonToggle, AllowToolsToggle, AllowWebsiteMcpToggle, FileAccessButton,
            AdvancedToolPermissionsExpander]);
        if (AdvancedToolPermissionsExpander.IsExpanded)
            stops.Add(AllowExtraInstallToggle);
        stops.Add(McpExpander);
        if (McpExpander.IsExpanded)
            stops.AddRange([LocalMcpJsonBox, CopyLocalMcpButton, TestLocalMcpButton, RemoteMcpPrimaryBox,
                CopyRemotePrimaryButton, RemoteMcpMirrorBox, CopyRemoteMirrorButton, SkillsDirBox, OpenSkillsDirButton,
                OpenOfficialMemePacksButton, ReloadLocalCapabilitiesButton]);
        return stops.Where(c => c.IsLoaded && c.Visibility == Visibility.Visible && c.IsEnabled && c.IsTabStop).ToArray();
    }

    internal void ApplyPalette(
        Brush card, Brush line, Brush text, Brush muted,
        Brush accent, Brush accentSoft, Brush? onAccentSoft = null, Brush? surface = null)
    {
        SetBrush("PaneCardBrush", card);
        SetBrush("PaneLineBrush", line);
        SetBrush("PaneTextBrush", text);
        SetBrush("PaneMutedBrush", muted);
        SetBrush("PaneAccentBrush", accent);
        SetBrush("PaneAccentSoftBrush", accentSoft);
        SetBrush("PaneOnAccentSoftBrush", onAccentSoft ?? accent);
        SetBrush("PaneSurfaceBrush", surface ?? card);
    }

    internal void ApplyCornerRadius(CornerRadius controlRadius)
    {
        bool rounded = controlRadius.TopLeft > 0;
        var cardRadius = new CornerRadius(rounded ? 10 : 0);
        foreach (var border in new[] { ModeCard, GuardrailsCard, McpCard })
            border.CornerRadius = cardRadius;
        McpExpander.CornerRadius = cardRadius;
        AdvancedToolPermissionsExpander.CornerRadius = controlRadius;
        OfficialIpPausedCard.CornerRadius = new CornerRadius(rounded ? 8 : 0);
        foreach (Control c in new Control[]
        {
            RefreshQuotaButton, GoLoginButton, SwitchToCustomFromBanButton,
            GoConnectionSettingsButton, SwitchToCustomFromPausedButton,
            PresetDeepSeekButton, PresetOpenAiButton, PresetAnthropicButton, PresetGeminiButton, PresetOllamaButton,
            ProtocolComboBox, BaseUrlBox, ApiKeyBox, ClearApiKeyButton, ModelComboBox, FetchModelsButton,
            SaveCustomButton, TestConnectionButton,
            CopyLocalMcpButton, TestLocalMcpButton, CopyRemotePrimaryButton, CopyRemoteMirrorButton, OpenSkillsDirButton, OpenOfficialMemePacksButton, ReloadLocalCapabilitiesButton
        })
        {
            c.CornerRadius = controlRadius;
        }
    }

    internal FrameworkElement SearchTarget(FrameworkElement field)
    {
        // Explain the prerequisite without changing AI mode or saving any credentials.
        for (var node = field; node is not null; node = node.Parent as FrameworkElement)
        {
            if (node == CustomPanel && node.Visibility == Visibility.Collapsed) return CustomModeRadio;
            if (node == OfficialPanel && node.Visibility == Visibility.Collapsed) return OfficialModeRadio;
        }
        return field;
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text.Get;
        string T(string key, string fallback)
        {
            string v = _text(key);
            return string.IsNullOrEmpty(v) || string.Equals(v, key, StringComparison.Ordinal) ? fallback : v;
        }

        OfficialDisclosureTitle.Text = T("aiDisclosureTitle", "官方 AI 使用与审核说明");
        OfficialDisclosureText.Text = T("aiOfficialConversationNotice", AiOfficialDisclosureCopy.ConversationNotice)
            + "\n\n" + T("aiOfficialDisclosure", AiOfficialDisclosureCopy.ReviewDetails);
        ApiKeyBox.PlaceholderText = _settings.HasCustomApiKey
            ? T("aiStoredKey", "已用 DPAPI 加密保存，留空不更改")
            : T("aiNewKey", "输入 API Key（本地 Ollama 可留空）");
        ModeCardTitle.Text = T("aiModeCardTitle", "AI 服务模式");
        ModeCardHint.Text = T("aiModeCardHint", "选择官网托管的官方 AI（哦鲸鲸），或接入你自己的 API 密钥（BYOK，本地 DPAPI 加密存储）。");
        OfficialModeRadio.Content = T("aiModeOfficial", "官方 AI（哦鲸鲸 · 免费额度）");
        CustomModeRadio.Content = T("aiModeCustom", "自定义 API（BYOK · 无官方限额）");
        RefreshQuotaButton.Content = T("aiRefreshQuota", "刷新额度");
        GoLoginButton.Content = T("aiGoLogin", "前往账号登录");
        SwitchToCustomFromBanButton.Content = T("aiSwitchToCustom", "切换为自定义 API");
        GoConnectionSettingsButton.Content = T("aiOpenConnectionSettings", "前往连接设置");
        SwitchToCustomFromPausedButton.Content = T("aiSwitchToCustom", "切换为自定义 API");
        OfficialIpPausedText.Text = T("aiIpDisabled", "IP 直连时官方 AI 不可用，请切换到域名线路。");

        PresetsLabel.Text = T("aiPresetsLabel", "快速预设");
        ProtocolLabel.Text = T("aiProtocolLabel", "接口协议");
        BaseUrlLabel.Text = T("aiBaseUrlLabel", "Base URL");
        ApiKeyLabel.Text = T("aiApiKeyLabel", "API Key");
        ClearApiKeyButton.Content = T("aiClearKey", "清除密钥");
        ApiKeyHint.Text = T("aiApiKeyHint", "使用 Windows DPAPI（CurrentUser）加密落盘，绝不明文保存、不写入日志、不向 MCP 暴露。");
        ModelLabel.Text = T("aiModelLabel", "模型名称");
        FetchModelsButton.Content = T("aiFetchModels", "拉取模型");
        SaveCustomButton.Content = T("aiSaveConfig", "保存配置");
        TestConnectionButton.Content = T("aiTestConnection", "测试连接");

        GuardrailsCardTitle.Text = T("aiGuardrailsTitle", "助手开关与安全护栏");
        ShowQuickButtonLabel.Text = T("aiShowQuickButtonLabel", "在主界面显示 AI 助手");
        ShowQuickButtonHint.Text = T("aiShowQuickButtonHint", "开启侧边栏时，入口在底部设置齿轮左侧。关闭侧边栏时，入口在顶栏运行日志左侧。");
        AutomationProperties.SetName(ShowQuickButtonToggle, ShowQuickButtonLabel.Text);
        AutomationProperties.SetLabeledBy(ShowQuickButtonToggle, ShowQuickButtonLabel);
        AutomationProperties.SetHelpText(ShowQuickButtonToggle, ShowQuickButtonHint.Text);
        AllowToolsLabel.Text = T("aiAllowToolsLabel", "允许 AI 调用启动器工具");
        AllowToolsHint.Text = T("aiAllowToolsHint", "复用内置 13 个 MCP 工具；修改设置自动创建 .bak 备份，删除仓库强制弹出原生确认窗。");
        AutomationProperties.SetName(AllowToolsToggle, AllowToolsLabel.Text);
        AutomationProperties.SetLabeledBy(AllowToolsToggle, AllowToolsLabel);
        AutomationProperties.SetHelpText(AllowToolsToggle, AllowToolsHint.Text);
        AdvancedToolPermissionsHeader.Text = T("aiAdvancedToolPermissions", "高级工具权限");
        AutomationProperties.SetName(AdvancedToolPermissionsExpander, AdvancedToolPermissionsHeader.Text);
        AllowExtraInstallLabel.Text = T("aiAllowExtraInstallLabel", "允许官方 AI 提议安装 MinGW 运行库");
        AllowExtraInstallHint.Text = T("aiAllowExtraInstallHint", "仅限当前已安装版本的清单，每次安装前都需要你确认。");
        AutomationProperties.SetName(AllowExtraInstallToggle, AllowExtraInstallLabel.Text);
        AutomationProperties.SetLabeledBy(AllowExtraInstallToggle, AllowExtraInstallLabel);
        AutomationProperties.SetHelpText(AllowExtraInstallToggle, AllowExtraInstallHint.Text);
        AllowWebsiteMcpLabel.Text = T("aiAllowWebsiteMcpLabel", "允许 AI 查询官网公开资料（FPS / 排障 / 工坊）");
        AllowWebsiteMcpHint.Text = T("aiAllowWebsiteMcpHint", "通过只读 Remote MCP（vi.ramirinko.top/mcp 及镜像回退）获取最新公开信息。");
        AutomationProperties.SetName(AllowWebsiteMcpToggle, AllowWebsiteMcpLabel.Text);
        AutomationProperties.SetLabeledBy(AllowWebsiteMcpToggle, AllowWebsiteMcpLabel);
        AutomationProperties.SetHelpText(AllowWebsiteMcpToggle, AllowWebsiteMcpHint.Text);

        McpCardTitle.Text = T("aiMcpCardTitle", "MCP 外部 AI 接入与内置 Skill");
        McpCardHint.Text = T("aiMcpCardHint", "可将 Launcher VI 直接接入 Claude Desktop、Cursor、Antigravity 等支持 MCP 的外部 AI 客户端。");
        AutomationProperties.SetName(McpExpander, McpCardTitle.Text);
        LocalMcpLabel.Text = T("aiLocalMcpLabel", "本地启动器 MCP（LauncherVI.exe --mcp）");
        CopyLocalMcpButton.Content = T("aiCopyJson", "一键复制 JSON");
        TestLocalMcpButton.Content = T("aiTestMcpHandshake", "测试 MCP 握手");
        RemoteMcpLabel.Text = T("aiRemoteMcpLabel", "官网公开只读 Remote MCP");
        CopyRemotePrimaryButton.Content = T("aiCopyUrl", "复制");
        CopyRemoteMirrorButton.Content = T("aiCopyUrl", "复制");
        AutomationProperties.SetName(CopyRemotePrimaryButton, $"{CopyRemotePrimaryButton.Content} {RemoteMcpPrimaryBox.Text}");
        AutomationProperties.SetName(CopyRemoteMirrorButton, $"{CopyRemoteMirrorButton.Content} {RemoteMcpMirrorBox.Text}");
        SkillsDirLabel.Text = T("aiSkillsDirLabel", "内置 Skill 目录");
        OpenSkillsDirButton.Content = T("aiOpenDir", "打开目录");
        RenderSkillBundleVersion();
        OpenOfficialMemePacksButton.Content = T("aiOpenMemePacks", "打开表情包目录");
        OfficialMemePacksHint.Text = T("aiOfficialMemePacksHint", "经审核并确认授权的 PNG 表情包放入该目录后，官方 AI 可按包名和 ID 引用；自定义 API 不使用。目录受 AI 文件工具保护。");
        UpdateFileAccessUi();
        ReloadLocalCapabilitiesLabel.Text = T("aiReloadLocalCapabilities", "刷新本地 MCP 与 Skill");
        AutomationProperties.SetName(ReloadLocalCapabilitiesButton, ReloadLocalCapabilitiesLabel.Text);
        LocalCapabilitiesReloadHint.Text = T("aiLocalCapabilitiesReloadHint",
            "重新读取当前安装目录的 .agents/skills，并刷新内置工具定义；内置 AI 下一轮即生效，无需重启启动器。外部 stdio 客户端需重启其 LauncherVI --mcp 子进程才能重新发现 tools/list。此操作不能热加载新的程序代码。");
        RenderLocalReloadStatus();
    }

    private string T(string key, string fallback)
    {
        string value = _text(key);
        return string.IsNullOrEmpty(value) || string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    private string F(string key, string fallback, params object?[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, T(key, fallback), args);

    internal void Refresh()
    {
        if (!IsLoaded || Visibility != Visibility.Visible) return;
        if (_pageLifetime is null)
        {
            _pageLifetime = new CancellationTokenSource();
            TestLocalMcpButton.IsEnabled = ReloadLocalCapabilitiesButton.IsEnabled = true;
            McpHandshakeStatusText.Visibility = CustomStatusText.Visibility = Visibility.Collapsed;
            RenderLocalReloadStatus();
        }
        CancelPendingOp();
        RefreshQuotaButton.IsEnabled = FetchModelsButton.IsEnabled = TestConnectionButton.IsEnabled = true;
        _settings = LauncherAiSettingsStore.Load();
        SyncControlsFromSettings();
        RefreshLocalMcpAndSkillsPaths();
        UpdateOfficialAccess();
    }

    internal void NotifyAccountStateChanged()
    {
        _settings = LauncherAiSettingsStore.Load();
        if (_pageLifetime is not null) UpdateOfficialAccess();
    }

    private void UpdateOfficialAccess()
    {
        bool disabled = LauncherOnlineStatus.AccountsDisabled;
        OfficialModeRadio.IsEnabled = GoLoginButton.IsEnabled = !disabled;
        ToolTipService.SetToolTip(OfficialModeRadio,
            disabled ? T("aiIpDisabled", "IP 直连时官方 AI 不可用，请切换到域名线路。") : null);
        if (_settings.Mode == AiServiceMode.Official) _ = RefreshOfficialQuotaAsync();
    }

    private void SyncControlsFromSettings()
    {
        _syncing = true;
        try
        {
            OfficialModeRadio.IsChecked = _settings.Mode == AiServiceMode.Official;
            CustomModeRadio.IsChecked = _settings.Mode == AiServiceMode.Custom;
            OfficialPanel.Visibility = _settings.Mode == AiServiceMode.Official ? Visibility.Visible : Visibility.Collapsed;
            CustomPanel.Visibility = _settings.Mode == AiServiceMode.Custom ? Visibility.Visible : Visibility.Collapsed;

            ProtocolComboBox.SelectedIndex = _settings.CustomProtocol switch
            {
                AiCustomProtocol.Anthropic => 1,
                AiCustomProtocol.Gemini => 2,
                _ => 0
            };
            BaseUrlBox.Text = _settings.CustomBaseUrl;
            ApiKeyBox.Password = string.Empty;
            ApiKeyBox.PlaceholderText = _settings.HasCustomApiKey
                ? T("aiStoredKey", "已用 DPAPI 加密保存，留空不更改")
                : T("aiNewKey", "输入 API Key（本地 Ollama 可留空）");
            ClearApiKeyButton.IsEnabled = _settings.HasCustomApiKey;
            ModelComboBox.Text = _settings.CustomModel;

            ShowQuickButtonToggle.IsOn = _settings.ShowHomeQuickButton;
            AllowToolsToggle.IsOn = _settings.AllowLauncherTools;
            AllowExtraInstallToggle.IsOn = _settings.AllowExtraInstall;
            AllowWebsiteMcpToggle.IsOn = _settings.AllowWebsiteMcp;
            SyncExtraInstallControlState();
            UpdateFileAccessUi();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SyncExtraInstallControlState()
    {
        bool available = _settings.Mode == AiServiceMode.Official && _settings.AllowLauncherTools;
        AllowExtraInstallToggle.IsEnabled = available;
    }

    private void RefreshLocalMcpAndSkillsPaths()
    {
        string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LauncherVI.exe");
        string escaped = JsonEncodedText.Encode(exePath).ToString();
        LocalMcpJsonBox.Text = $"{{\n  \"mcpServers\": {{\n    \"launcher-vi\": {{\n      \"command\": \"{escaped}\",\n      \"args\": [\"--mcp\"]\n    }}\n  }}\n}}";

        string skillsPath = Path.Combine(AppContext.BaseDirectory, ".agents", "skills");
        SkillsDirBox.Text = skillsPath;
        RenderSkillBundleVersion();
    }

    private void RenderSkillBundleVersion()
    {
        var status = AiOfficialSkillBundleUpdater.Status;
        if (string.IsNullOrWhiteSpace(status.Version))
        {
            SkillsBundleVersionText.Text = T("aiOfficialSkillsVersionUnknown", "官方 Skill 套件：尚未同步版本");
            return;
        }
        string version = status.Version;
        string suffix = status.Error is null
            ? T("aiOfficialSkillsVersionVerified", "已验证")
            : T("aiOfficialSkillsVersionStale", "更新检查失败，将继续使用已验证版本");
        SkillsBundleVersionText.Text = F("aiOfficialSkillsVersion", "官方 Skill 套件 v{0} · {1}", version, suffix);
    }

    private async Task RefreshOfficialQuotaAsync()
    {
        if (_pageLifetime is null) return;
        CancelPendingOp();
        RefreshQuotaButton.IsEnabled = false;
        OfficialQuotaSummaryText.Text = T("aiQuotaLoading", "正在查询官方 AI 额度…");
        OfficialModelMetaText.Text = string.Empty;
        OfficialResetText.Text = string.Empty;
        OfficialAuthInfoBar.IsOpen = false;
        OfficialBannedInfoBar.IsOpen = false;
        OfficialStreakInfoBar.IsOpen = false;
        OfficialIpPausedCard.Visibility = LauncherOnlineStatus.AccountsDisabled ? Visibility.Visible : Visibility.Collapsed;
        if (LauncherOnlineStatus.AccountsDisabled)
        {
            OfficialModelLockIcon.Glyph = "\uE72E";
            OfficialModelTitleText.Text = T("aiQuotaLocked", "官方模型 · 哦鲸鲸（已锁定）");
            OfficialModelStatusText.Text = OfficialIpPausedText.Text = T("aiIpDisabled", "IP 直连时官方 AI 不可用，请切换到域名线路。");
            OfficialModelBadgeText.Text = OfficialQuotaSummaryText.Text = T("aiPaused", "已暂停");
            OfficialModelRow.Opacity = 0.78;
            OfficialQuotaProgress.Visibility = Visibility.Collapsed;
            OfficialQuotaProgress.Value = 0;
            return;
        }

        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;
        try
        {
            AiQuotaStatus status = await AiProtocolClient.GetOfficialQuotaAsync(ct).ConfigureAwait(true);
            if (!Current(ct) || LauncherOnlineStatus.AccountsDisabled)
                return;
            RenderOfficialQuota(status);
        }
        catch (Exception)
        {
            if (Current(ct)) OfficialQuotaSummaryText.Text = T("aiQuotaFailed", "暂时无法获取官方 AI 额度。");
        }
        finally
        {
            if (Current(ct)) RefreshQuotaButton.IsEnabled = !LauncherOnlineStatus.AccountsDisabled;
        }
    }

    private void RenderOfficialQuota(AiQuotaStatus q)
    {
        if (AiOfficialAccessPolicy.IsOfficialModelLocked(LauncherAuth.IsSignedIn) ||
            string.Equals(q.ErrorCode, "auth_required", StringComparison.Ordinal))
        {
            OfficialModelLockIcon.Glyph = "\uE72E"; // Lock
            OfficialModelTitleText.Text = F("aiQuotaLocked", "官方模型 · 哦鲸鲸（已锁定）");
            OfficialModelStatusText.Text = T("aiQuotaLoginRequired", "请先登录启动器账号解锁官方模型");
            OfficialModelBadgeText.Text = T("aiLocked", "登录后解锁");
            OfficialModelRow.Opacity = 0.78;

            OfficialAuthInfoBar.Title = T("aiQuotaLoginRequired", "请先登录启动器账号解锁官方模型");
            OfficialAuthInfoBar.Message = T("aiQuotaLoginRequired", "官方 AI（哦鲸鲸）严格要求登录启动器账号后使用，未登录状态下已锁定不可发送；或可切换为自定义 API（BYOK）。");
            OfficialAuthInfoBar.IsOpen = true;
            OfficialQuotaSummaryText.Text = T("aiQuotaLocked", "未登录账号 · 官方模型已锁定");
            OfficialQuotaProgress.Visibility = Visibility.Collapsed;
            OfficialQuotaProgress.Value = 0;
            OfficialResetText.Text = string.Empty;
            return;
        }

        OfficialModelLockIcon.Glyph = "\uE785"; // Unlock
        OfficialModelRow.Opacity = 1.0;

        var restriction = AiModerationNotice.Restriction(q, T);
        OfficialModelTitleText.Text = string.IsNullOrWhiteSpace(q.Model)
            ? F("aiOfficialModel", "官方模型 · {0}", q.PersonaName)
            : F("aiOfficialModelNamed", "官方模型 · {0} ({1})", q.PersonaName, q.Model);
        OfficialModelStatusText.Text = restriction is not null ? T("aiPaused", "已暂停") : T("aiUnlocked", "已解锁");
        OfficialModelBadgeText.Text = q.IsUnlimited && q.Ok && restriction is null
            ? GetUnlimitedBadge(q) : OfficialModelStatusText.Text;

        if (restriction is not null)
        {
            OfficialModelLockIcon.Glyph = "\uE72E";
            OfficialBannedInfoBar.Title = restriction;
            OfficialBannedInfoBar.Message = string.Empty;
            OfficialBannedInfoBar.IsOpen = true;
        }
        else if (q.AbuseWarnCount > 0 && !q.IsUnlimited)
        {
            OfficialStreakInfoBar.Title = F("aiWarningCount", "官方 AI 使用警告（第 {0} 次）", q.AbuseWarnCount);
            OfficialStreakInfoBar.Message = T("aiWarning", "再次违规将暂时禁言。");
            OfficialStreakInfoBar.IsOpen = true;
        }

        if (!q.HasQuotaDetails)
        {
            OfficialQuotaSummaryText.Text = restriction is not null ? string.Empty :
                string.IsNullOrWhiteSpace(q.ErrorMessage) ? T("aiQuotaFailed", "暂时无法获取官方 AI 额度。") : q.ErrorMessage;
            OfficialQuotaProgress.Visibility = Visibility.Collapsed;
            OfficialQuotaProgress.Value = 0;
            return;
        }

        OfficialQuotaProgress.Visibility = !q.IsUnlimited && q.LimitingPercent.HasValue
            ? Visibility.Visible : Visibility.Collapsed;
        OfficialQuotaProgress.Value = q.LimitingPercent ?? 0;
        OfficialQuotaSummaryText.Text = q.FormatSummary(T);
        OfficialModelMetaText.Text = string.IsNullOrWhiteSpace(q.Model)
            ? F("aiStatus", "状态：{0}", q.Enabled ? T("aiRunning", "运行中") : T("aiOffline", "管理员暂未开放"))
            : F("aiModelStatus", "当前模型：{0} · {1}", q.Model, q.Enabled ? T("aiRunning", "运行中") : T("aiOffline", "暂未开放"));
        OfficialResetText.Text = q.IsUnlimited ? string.Empty : q.QuotaMode switch
        {
            "fixed" => T("aiQuotaFixed", "5 小时和 7 天额度各自从首次产生用量时开始计时，到期全部恢复。下次使用时重新计时。"),
            "rolling" => T("aiQuotaRolling", "额度按最近 5 小时和 7 天的用量滚动恢复。"),
            _ => string.Empty
        };
    }

    private void ModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing)
            return;
        var mode = CustomModeRadio.IsChecked == true ? AiServiceMode.Custom : AiServiceMode.Official;
        if (mode == _settings.Mode)
            return;
        CancelPendingOp();
        FetchModelsButton.IsEnabled = TestConnectionButton.IsEnabled = true;
        CommitSettings(_settings with { Mode = mode });
        SyncControlsFromSettings();
        if (mode == AiServiceMode.Official)
            _ = RefreshOfficialQuotaAsync();
    }

    private void SwitchToCustom_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingOp();
        CommitSettings(_settings with { Mode = AiServiceMode.Custom });
        SyncControlsFromSettings();
    }

    private void GoLoginButton_Click(object sender, RoutedEventArgs e) =>
        AccountLoginRequested?.Invoke(this, EventArgs.Empty);

    private void GoConnectionSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (OpenConnectionSettingsRequested is not null)
        {
            OpenConnectionSettingsRequested.Invoke(this, EventArgs.Empty);
            return;
        }
        for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is SettingsPane pane)
            {
                pane.SelectConnectionCategory();
                return;
            }
        }
    }

    private void RefreshQuotaButton_Click(object sender, RoutedEventArgs e) =>
        _ = RefreshOfficialQuotaAsync();

    private void PresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id)
            return;
        var preset = LauncherAiSettings.Presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
            return;

        _syncing = true;
        try
        {
            ProtocolComboBox.SelectedIndex = preset.Protocol switch
            {
                AiCustomProtocol.Anthropic => 1,
                AiCustomProtocol.Gemini => 2,
                _ => 0
            };
            BaseUrlBox.Text = preset.BaseUrl;
            ModelComboBox.Text = preset.SuggestedModel;
        }
        finally
        {
            _syncing = false;
        }
        SaveCustomFieldsFromUi(showStatus: true, statusMessage: F("aiPresetSaved", "已应用并保存 {0} 预设。", preset.DisplayName));
    }

    private void ProtocolComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing)
            return;
        SaveCustomFieldsFromUi(showStatus: false);
    }

    private void CustomField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncing)
            return;
        SaveCustomFieldsFromUi(showStatus: false);
    }

    private void SaveCustomButton_Click(object sender, RoutedEventArgs e) =>
        SaveCustomFieldsFromUi(showStatus: true, statusMessage: T("aiSaved", "已保存配置和 .bak 备份，密钥已加密。"));

    private void ClearApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        ApiKeyBox.Password = string.Empty;
        CommitSettings(_settings with { CustomApiKeyProtected = string.Empty });
        SyncControlsFromSettings();
        ShowCustomStatus(T("aiKeyCleared", "已清除保存的 API Key。"));
    }

    private LauncherAiSettings BuildDraftFromUi()
    {
        var proto = ProtocolComboBox.SelectedIndex switch
        {
            1 => AiCustomProtocol.Anthropic,
            2 => AiCustomProtocol.Gemini,
            _ => AiCustomProtocol.OpenAi
        };
        return _settings.WithCustomProvider(proto, BaseUrlBox.Text, ModelComboBox.Text ?? string.Empty, ApiKeyBox.Password);
    }

    private void SaveCustomFieldsFromUi(bool showStatus, string? statusMessage = null)
    {
        var updated = BuildDraftFromUi();
        bool endpointChanged = updated.CustomBaseUrl != _settings.CustomBaseUrl || updated.CustomProtocol != _settings.CustomProtocol;
        bool hadFetchedModels = ModelComboBox.Items.Count > 0;
        if (endpointChanged)
            CancelPendingOp();
        CommitSettings(updated);
        if (endpointChanged || !string.IsNullOrEmpty(ApiKeyBox.Password))
            SyncControlsFromSettings();
        if (showStatus && !string.IsNullOrWhiteSpace(statusMessage))
            ShowCustomStatus(statusMessage);
        else if (endpointChanged && hadFetchedModels)
            ShowCustomStatus(T("aiEndpointChangedHint", "接口地址或协议已变更，建议点击「拉取模型」刷新列表。"));
    }

    private string DescribeAiException(Exception ex, string context)
    {
        LauncherLog.Write("ai", $"{context} failed: {ex.GetType().Name}");
        if (ex is AiApiException api)
        {
            if (api.StatusCode is 401 or 403)
                return T("aiErrorAuth", "认证失败（401/403），请检查 API Key 是否有效或有对应权限。");
            if (api.StatusCode == 404)
                return T("aiErrorNotFound", "接口地址不存在（404），请检查 Base URL 与接口协议是否匹配。");
            if (api.StatusCode == 429)
                return T("aiErrorRateLimit", "请求过于频繁或额度不足（429），请稍后重试或检查账户余额。");
            if (api.StatusCode >= 500)
                return T("aiErrorServer", "服务端暂时异常（5xx），请稍后重试。");
            if (api.ErrorCode == "invalid_base_url")
                return T("aiErrorInvalidUrl", "Base URL 格式无效，请填写完整的 http(s) 地址。");
            if (api.ErrorCode == "missing_model")
                return T("aiErrorMissingModel", "请先填写或选择一个模型名称。");
            return !string.IsNullOrWhiteSpace(api.Message) ? api.Message
                : T("aiErrorUnknown", "请求未能完成，请检查网络、代理和配置后重试。");
        }
        if (ex is TaskCanceledException or TimeoutException)
            return T("aiErrorTimeout", "连接超时，请检查网络或代理设置后重试。");
        if (ex is System.Net.Http.HttpRequestException http)
        {
            if (http.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return T("aiErrorAuth", "认证失败（401/403），请检查 API Key 是否有效或有对应权限。");
            if (http.StatusCode == System.Net.HttpStatusCode.NotFound)
                return T("aiErrorNotFound", "接口地址不存在（404），请检查 Base URL 与接口协议是否匹配。");
            if (http.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                return T("aiErrorRateLimit", "请求过于频繁或额度不足（429），请稍后重试或检查账户余额。");
            if (http.InnerException is System.Security.Authentication.AuthenticationException)
                return T("aiErrorTls", "SSL/TLS 安全连接校验失败，请检查系统时间或代理证书。");
            return T("aiErrorNetwork", "无法连接到服务器（DNS 解析或网络受阻），请检查地址与代理。");
        }
        if (ex is JsonException or InvalidDataException)
            return T("aiErrorInvalidResponse", "服务器返回格式异常，请确认接口协议与 Base URL 是否匹配。");
        if (ex is System.ComponentModel.Win32Exception or FileNotFoundException or UnauthorizedAccessException)
            return T("aiErrorMcpStart", "无法启动本地 MCP 进程，请检查启动器安装目录完整性与权限。");
        return T("aiErrorUnknown", "请求未能完成，请检查网络、代理和配置后重试。");
    }

    private async void FetchModelsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pageLifetime is null) return;
        SaveCustomFieldsFromUi(showStatus: false);
        CancelPendingOp();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;

        FetchModelsButton.IsEnabled = false;
        TestConnectionButton.IsEnabled = true;
        ShowCustomStatus(T("aiFetching", "正在获取模型列表…"));
        try
        {
            string key = _settings.GetDecryptedApiKey();
            IReadOnlyList<string> models = await AiProtocolClient.FetchModelsAsync(_settings, key, ct).ConfigureAwait(true);
            if (!Current(ct))
                return;

            string current = ModelComboBox.Text;
            ModelComboBox.Items.Clear();
            foreach (string m in models)
                ModelComboBox.Items.Add(m);
            if (!string.IsNullOrWhiteSpace(current))
                ModelComboBox.Text = current;
            else if (models.Count > 0)
                ModelComboBox.Text = models[0];

            ShowCustomStatus(models.Count > 0 ? F("aiFetched", "已获取 {0} 个模型。", models.Count) : T("aiNoModels", "列表为空，请手动输入模型名称。"));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (Current(ct)) ShowCustomStatus(F("aiFetchFailed", "获取模型失败：{0}", DescribeAiException(ex, "fetch_models")));
        }
        finally
        {
            if (Current(ct)) FetchModelsButton.IsEnabled = true;
        }
    }

    private async void TestConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pageLifetime is null) return;
        SaveCustomFieldsFromUi(showStatus: false);
        CancelPendingOp();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;

        TestConnectionButton.IsEnabled = false;
        FetchModelsButton.IsEnabled = true;
        ShowCustomStatus(T("aiTesting", "正在测试连接…"));
        try
        {
            string key = _settings.GetDecryptedApiKey();
            var result = await AiProtocolClient.TestConnectionAsync(_settings, key, ct).ConfigureAwait(true);
            if (!Current(ct))
                return;
            ShowCustomStatus(result.Ok
                ? F("aiConnected", "连接成功（{0} ms）：{1}", result.LatencyMs, result.Summary)
                : F("aiConnectFailed", "连接失败（{0} ms）：{1}", result.LatencyMs, result.Summary));
        }
        catch (Exception ex)
        {
            if (Current(ct)) ShowCustomStatus(F("aiConnectFailed", "连接失败（{0} ms）：{1}", 0, DescribeAiException(ex, "test_connection")));
        }
        finally
        {
            if (Current(ct)) TestConnectionButton.IsEnabled = true;
        }
    }

    private void GuardrailToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncing)
            return;
        bool canToggleExtra = _settings.Mode == AiServiceMode.Official && AllowToolsToggle.IsOn;
        if (ReferenceEquals(sender, AllowExtraInstallToggle) && !canToggleExtra)
        {
            SyncControlsFromSettings();
            return;
        }
        CommitSettings(_settings with
        {
            ShowHomeQuickButton = ShowQuickButtonToggle.IsOn,
            AllowLauncherTools = AllowToolsToggle.IsOn,
            AllowExtraInstall = canToggleExtra ? AllowExtraInstallToggle.IsOn : _settings.AllowExtraInstall,
            AllowWebsiteMcp = AllowWebsiteMcpToggle.IsOn
        });
        SyncExtraInstallControlState();
    }

    private void CopyLocalMcpButton_Click(object sender, RoutedEventArgs e)
    {
        CopyToClipboard(LocalMcpJsonBox.Text);
        ShowMcpStatus(T("aiJsonCopied", "已复制本地 MCP JSON 配置。"));
    }

    private void CopyUrlButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url)
        {
            CopyToClipboard(url);
            ShowMcpStatus(F("aiCopied", "已复制 {0}", url));
        }
    }

    private async void TestLocalMcpButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pageLifetime is null || !TestLocalMcpButton.IsEnabled) return;
        var page = _pageLifetime.Token;
        TestLocalMcpButton.IsEnabled = false;
        ShowMcpStatus(T("aiHandshake", "正在测试 LauncherVI --mcp 握手…"));
        try
        {
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LauncherVI.exe");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(page);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var ct = timeout.Token;
            string? line = await Task.Run(() => RunMcpHandshakeAsync(exePath, ct), ct).ConfigureAwait(true);
            if (Current(page)) ShowMcpStatus(FormatMcpHandshake(line));
        }
        catch (OperationCanceledException)
        {
            if (Current(page)) ShowMcpStatus(F("aiHandshakeFailed", "MCP 握手失败：{0}",
                T("repositoryPickerRefreshFailedTimeout", "请求超时")));
        }
        catch (Exception ex)
        {
            if (Current(page)) ShowMcpStatus(F("aiHandshakeFailed", "MCP 握手失败：{0}", DescribeAiException(ex, "mcp_handshake")));
        }
        finally
        {
            if (Current(page)) TestLocalMcpButton.IsEnabled = true;
        }
    }

    private static async Task<string?> RunMcpHandshakeAsync(string exePath, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--mcp",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardInputEncoding = new UTF8Encoding(false)
            }
        };
        ct.ThrowIfCancellationRequested();
        proc.Start();
        try
        {
            // A child can fill stderr before reading stdin or finish its first line
            // and block on further stdout. Drain both from the outset, retaining no stderr.
            var errors = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var reply = ReadReplyAsync();
            await proc.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"launcher-self-test","version":"1.0"}}}""".AsMemory(), ct)
                .ConfigureAwait(false);
            proc.StandardInput.Close();
            await Task.WhenAll(errors, reply, proc.WaitForExitAsync(ct)).WaitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0) throw new InvalidOperationException();
            return await reply.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                or TimeoutException or NotSupportedException or AggregateException) { }
        }

        async Task<string?> ReadReplyAsync()
        {
            var chunk = new char[1024];
            var line = new StringBuilder();
            bool complete = false;
            int count;
            while ((count = await proc.StandardOutput.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                if (complete) continue;
                int end = Array.IndexOf(chunk, '\n', 0, count);
                line.Append(chunk, 0, end < 0 ? count : end);
                if (line.Length > 16384) throw new InvalidDataException();
                complete = end >= 0;
            }
            return line.ToString();
        }
    }

    private string FormatMcpHandshake(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return T("aiNoResponse", "MCP 握手无响应（标准输出为空）。");

        if (JsonNode.Parse(line) is JsonObject obj && obj["jsonrpc"]?.GetValue<string>() == "2.0"
            && obj["id"]?.GetValue<int>() == 1 && obj["error"] is null && obj["result"] is JsonObject res &&
            res["serverInfo"] is JsonObject info)
        {
            string name = info["name"]?.GetValue<string>() ?? "launcher-vi";
            string ver = info["version"]?.GetValue<string>() ?? "?";
            string proto = res["protocolVersion"]?.GetValue<string>() ?? "?";
            return F("aiHandshakeOk", "MCP 握手成功：{0} v{1}（协议 {2}）", name, ver, proto);
        }
        return T("aiInvalidJson", "MCP 握手返回的 JSON 异常。");
    }

    private async void ReloadLocalCapabilitiesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pageLifetime is null || !ReloadLocalCapabilitiesButton.IsEnabled) return;
        var page = _pageLifetime.Token;
        ReloadLocalCapabilitiesButton.IsEnabled = false;
        _localReloadState = "loading";
        RenderLocalReloadStatus();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(page);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await AiOfficialSkillBundleUpdater.CheckForUpdatesAsync(timeout.Token).ConfigureAwait(true);
            timeout.Token.ThrowIfCancellationRequested();
            var snapshot = await AiChatOrchestrator.ReloadLocalCapabilitiesAsync(timeout.Token).ConfigureAwait(true);
            timeout.Token.ThrowIfCancellationRequested();
            if (!Current(page)) return;
            _lastReloadSnapshot = snapshot;
            RenderSkillBundleVersion();
            _localReloadCompletedAt = DateTimeOffset.Now;
            RefreshLocalMcpAndSkillsPaths();
            SkillsDirBox.Text = _lastReloadSnapshot.SkillsPath;
            _localReloadState = "success";
        }
        catch (OperationCanceledException)
        {
            if (Current(page)) _localReloadState = "cancelled";
        }
        catch
        {
            // Do not show exception text, credentials or filesystem details in a refresh error.
            if (Current(page)) _localReloadState = "failed";
        }
        finally
        {
            if (Current(page))
            {
                ReloadLocalCapabilitiesButton.IsEnabled = true;
                RenderLocalReloadStatus();
            }
        }
    }

    private void RenderLocalReloadStatus()
    {
        string message = _localReloadState switch
        {
            "loading" => T("aiLocalCapabilitiesReloading", "正在刷新本地 MCP 与 Skill…"),
            "cancelled" => T("aiLocalCapabilitiesReloadCancelled", "刷新已超时或取消，仍使用上一份可用内容。请稍后重试。"),
            "failed" => T("aiLocalCapabilitiesReloadFailed", "无法刷新本地 MCP 与 Skill，仍使用上一份可用内容。请检查安装目录的读取权限后重试。"),
            "success" when _lastReloadSnapshot is { } snapshot =>
                F("aiLocalCapabilitiesReloaded", "已刷新 {0} 个 MCP 工具、{1} 份 Skill（{2:T}）。内置 AI 下一轮使用新内容。",
                    snapshot.ToolCount, snapshot.SkillCount, _localReloadCompletedAt)
                + (snapshot.SkillsDirectoryMissing ? " " + T("aiLocalSkillsDirectoryMissing", "当前安装目录没有 Skill 文件夹；本地 MCP 工具仍可使用。") : string.Empty)
                + (snapshot.SkippedCount > 0 ? " " + F("aiLocalSkillsSkipped", "有 {0} 项因链接、格式、读取权限或大小限制未载入。", snapshot.SkippedCount) : string.Empty),
            _ => string.Empty
        };
        LocalCapabilitiesReloadStatus.Text = message;
        LocalCapabilitiesReloadStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenSkillsDirButton_Click(object sender, RoutedEventArgs e)
    {
        string path = SkillsDirBox.Text;
        try
        {
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else
                ShowMcpStatus(F("aiDirMissing", "目录不存在：{0}", path));
        }
        catch (Exception ex)
        {
            ShowMcpStatus(F("aiDirFailed", "打开目录失败：{0}", ex.Message));
        }
    }

    private void OpenOfficialMemePacksButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = LauncherPaths.EnsureDir(Path.Combine(LauncherPaths.DataDir, "ai-meme-packs"));
            LauncherPaths.RevealInExplorer(path);
        }
        catch (Exception)
        {
            ShowMcpStatus(T("aiOfficialMemePacksOpenFailed", "无法打开表情包目录。"));
        }
    }

    private void CommitSettings(LauncherAiSettings updated)
    {
        _settings = LauncherAiSettingsStore.Save(updated);
        SettingsChanged?.Invoke(this, _settings);
    }

    private void ShowCustomStatus(string message)
    {
        CustomStatusText.Text = message;
        CustomStatusText.Visibility = Visibility.Visible;
    }

    private void ShowMcpStatus(string message)
    {
        McpHandshakeStatusText.Text = message;
        McpHandshakeStatusText.Visibility = Visibility.Visible;
    }

    private string GetUnlimitedBadge(AiQuotaStatus quota) => quota.ExemptReason?.ToLowerInvariant() switch
    {
        "cocreator" => T("aiCoCreator", "共创不限额"),
        "owner" => T("aiOwner", "站长不限额"),
        "admin" => T("aiAdmin", "管理员不限额"),
        _ => T("aiUnlimited", "不限额")
    };

    private static void CopyToClipboard(string text)
    {
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
    }

    private void CancelPendingOp()
    {
        if (_opCts is not null)
        {
            try { _opCts.Cancel(); } catch { }
            _opCts.Dispose();
            _opCts = null;
        }
    }

    private void SetBrush(string key, Brush source)
    {
        if (Resources[key] is SolidColorBrush target && source is SolidColorBrush src)
            target.Color = src.Color;
    }
}
