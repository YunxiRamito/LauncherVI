using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// 设置 → 通用：界面语言。
///
/// 语言本身一直由 <see cref="LauncherText"/> 按系统区域解析（跟随系统）；这里只让人
/// 显式指定其中一种。选择存进 <c>Ui.Language</c>（空串 = 跟随系统），真正的界面重刷
/// 在外壳那边做 —— 主窗口所有文案都由它手里的那一份 <see cref="LauncherText"/> 现取，
/// 本页只管把"用户选了哪个语言"发出去。
/// </summary>
public sealed partial class SettingsPane
{
    /// <summary>用户切换了界面语言；参数是语言代码，空串表示跟随系统。</summary>
    internal event Action<string>? LanguageChangeRequested;

    // 建条目与回显选中都会触发 SelectionChanged，用它在程序化赋值期间挡住回调，
    // 免得把"界面正在重设自己"当成用户改设置。
    private bool _languageReady;

    /// <summary>
    /// 重设语言下拉框：标签、说明、候选条目与当前选中。
    ///
    /// 条目只在第一次本地化时建好（候选集合 = 词表里真实存在的语言，见
    /// <see cref="LauncherText.AvailableLanguages"/>），之后只改"跟随系统"那条的文字。
    /// 换语言时不整份重建是有原因的：本方法正是在下拉框自己的 SelectionChanged
    /// 回调链里跑（用户选择 → 外壳重刷界面 → 这里重设），把正在回显的控件清空重填，
    /// 选中态会被 WinUI 丢掉。
    /// </summary>
    private void UpdateLanguageControls()
    {
        if (LanguageSelector is null)
            return;

        LanguageLabel.Text = _text("settingsLanguage");
        LanguageDescription.Text = _text("settingsLanguageDescription");
        AutomationProperties.SetName(LanguageSelector, _text("settingsLanguage"));
        AutomationProperties.SetLabeledBy(LanguageSelector, LanguageLabel);
        UpdateOneClickLaunchLabels();

        IReadOnlyList<(string Code, string Self)> available = _launcherText is null
            ? Array.Empty<(string Code, string Self)>()
            : _launcherText.AvailableLanguages();
        bool rebuild = LanguageSelector.Items.Count != available.Count + 1;
        _languageReady = false;
        try
        {
            if (rebuild)
            {
                LanguageSelector.Items.Clear();
                LanguageSelector.Items.Add(new ComboBoxItem { Content = _text("settingsLanguageFollowSystem"), Tag = string.Empty });
                foreach (var (code, self) in available)
                    LanguageSelector.Items.Add(new ComboBoxItem { Content = self, Tag = code });
            }
            else if (LanguageSelector.Items[0] is ComboBoxItem followSystem)
            {
                followSystem.Content = _text("settingsLanguageFollowSystem");
            }

            // 选中项以设置里存的覆盖值为准：空串就是"跟随系统"这一行。
            string current = _launcherText?.LanguageOverride ?? string.Empty;
            LanguageSelector.SelectedIndex = IndexOfLanguage(current);
        }
        finally
        {
            _languageReady = true;
        }
    }

    private int IndexOfLanguage(string code)
    {
        for (int index = 0; index < LanguageSelector.Items.Count; index++)
        {
            if (LanguageSelector.Items[index] is ComboBoxItem { Tag: string tag } &&
                string.Equals(tag, code, StringComparison.OrdinalIgnoreCase))
                return index;
        }
        return 0;
    }

    private void LanguageSelector_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_languageReady || LanguageSelector.SelectedItem is not ComboBoxItem { Tag: string code })
            return;
        // 回显（选中项本来就等于已存的值）不算改动，别为它白跑一遍整窗重建。
        if (string.Equals(code, _launcherText?.LanguageOverride ?? string.Empty, StringComparison.Ordinal))
            return;

        LanguageChangeRequested?.Invoke(code);
    }

    private void UpdateOneClickLaunchLabels()
    {
        if (OneClickLaunchLabel is null || OneClickLaunchDescription is null || OneClickLaunchToggle is null)
            return;
        string lang = _launcherText?.Language ?? "zh-CN";
        string label = _text("oneClickLaunchLabel");
        if (string.Equals(label, "oneClickLaunchLabel", StringComparison.Ordinal))
        {
            label = lang switch
            {
                "zh-Hant" => "一鍵啟動",
                "en" => "One-click launch",
                "ja" => "ワンクリック起動",
                _ => "一键启动",
            };
        }
        string desc = _text("oneClickLaunchDescription");
        if (string.Equals(desc, "oneClickLaunchDescription", StringComparison.Ordinal))
        {
            desc = lang switch
            {
                "zh-Hant" => "開啟後，點擊部署或更新完成時會自動繼續預編譯並啟動遊戲；關閉時需手動再次點擊。",
                "en" => "When enabled, deploying or updating automatically continues to precompile and launch the game. When off, click again to start.",
                "ja" => "オンにすると、配置や更新の完了後に自動でプリコンパイルと起動を続けます。オフの場合はもう一度クリックして起動します。",
                _ => "开启后，点击部署或更新完成时会自动继续预编译并启动游戏；关闭时需手动再次点击。",
            };
        }
        OneClickLaunchLabel.Text = label;
        OneClickLaunchDescription.Text = desc;
        AutomationProperties.SetName(OneClickLaunchToggle, label);
        AutomationProperties.SetHelpText(OneClickLaunchToggle, desc);
    }

    private static readonly IReadOnlyDictionary<string, string> CategorySearchKeywords =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["general"] = "通用 语言 托盘 关闭 窗口 比例 缩放 内存 清理 快捷栏 一键启动 language tray window ratio scale memory cleanup rail one-click launch 言語 トレイ ウィンドウ スケール メモリ ワンクリック",
            ["notifications"] = "通知 消息 提醒 提示 notification message alert notice 通知 メッセージ",
            ["account"] = "账号 账户 登录 登出 头像 头衔 星探 遥测 弹幕 account login sign in avatar rank scout telemetry アカウント ログイン スカウト",
            ["personalization"] = "个性化 外观 主题 深色 浅色 主题包 材质 云母 亚克力 动效 圆角 音效 theme dark light mica acrylic sound personalization パーソナライズ テーマ サウンド",
            ["widgets"] = "小组件 卡片 弹幕 主页 挂件 widget card danmaku dashboard ウィジェット カード 弾幕",
            ["connection"] = "连接 网络 下载源 路线 测速 代理 proxy R2 CC 额度 IP 直连 connection route latency quota network 接続 プロキシ 回線 速度",
            ["gameDirectory"] = "目录 存储 游戏路径 磁盘 空间 分析 缓存 着色器 数据 迁移 storage directory path disk space cache shader data migrate ディレクトリ ストレージ キャッシュ 移行",
            ["launchParams"] = "启动参数 画质 分辨率 DLSS FSR 光追 帧生成 改键 按键 绑定 锁定 覆盖 推荐画质 launch params graphics resolution raytracing framegen keybind controls ini pin override 起動オプション 画質 キー設定",
            ["savesSection"] = "存档 备份 还原 槽位 同步 save backup restore slot セーブ バックアップ 復元",
            ["repositorySection"] = "仓库 版本 卸载 纳管 导入 健康检查 诊断 端口 repository version uninstall adopt health check port リポジトリ バージョン アンインストール ヘルスチェック",
            ["precompile"] = "预编译 着色器 管线 nvidia 缓存 precompile shader pipeline cache プリコンパイル シェーダー",
            ["modsSection"] = "mod 模组 菜单 扩展 启用 停用 mod menu enable disable",
            ["updates"] = "更新 检查 静默 镜像 更新源 自动更新 日志 update check silent mirror source changelog アップデート 更新 サイレント",
            ["workshopSection"] = "创意工坊 工坊 预设 主题包 下载 workshop preset store theme ワークショップ プリセット",
            ["pluginsSection"] = "插件 权限 能力 安全 回退 安装 卸载 plugin permission capability rollback プラグイン 権限 ロールバック",
            ["aiIntegration"] = "ai 接入 鲸鲸 助手 模型 mcp ollama openai api 记忆 assistant model memory",
            ["about"] = "关于 版本 协议 贡献者 开源 官网 日志 about version license contributor github バージョン ライセンス",
        };

    private void UpdateNavSearchLocalization()
    {
        if (NavSearchBox is null || NavSearchEmptyText is null)
            return;
        string lang = _launcherText?.Language ?? "zh-CN";
        string placeholder = _text("settingsNavSearchPlaceholder");
        if (string.Equals(placeholder, "settingsNavSearchPlaceholder", StringComparison.Ordinal))
        {
            placeholder = lang switch
            {
                "zh-Hant" => "搜尋設定（代理、快取、改鍵、權限…）",
                "en" => "Search settings (proxy, cache, keys…)",
                "ja" => "設定を検索（プロキシ、キャッシュ、キー…）",
                _ => "搜索设置（代理、缓存、改键、权限…）",
            };
        }
        string empty = _text("settingsNavSearchEmpty");
        if (string.Equals(empty, "settingsNavSearchEmpty", StringComparison.Ordinal))
        {
            empty = lang switch
            {
                "zh-Hant" => "沒有符合的設定頁面",
                "en" => "No matching settings pages",
                "ja" => "一致する設定ページがありません",
                _ => "没有匹配的设置页面",
            };
        }
        NavSearchBox.PlaceholderText = placeholder;
        AutomationProperties.SetName(NavSearchBox, placeholder);
        NavSearchEmptyText.Text = empty;
    }

    private void NavSearchBox_TextChanged(object sender, TextChangedEventArgs args) =>
        ApplyNavSearchFilter();

    private void NavSearchBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key == Windows.System.VirtualKey.Down)
        {
            int first = FirstVisibleCategoryIndex();
            if (first >= 0)
            {
                args.Handled = true;
                FocusControl(_categories[first]);
            }
        }
        else if (args.Key == Windows.System.VirtualKey.Enter)
        {
            int first = FirstVisibleCategoryIndex();
            if (first >= 0)
            {
                args.Handled = true;
                OpenCategoryPage(first, focusDetail: true);
            }
        }
    }

    private void ApplyNavSearchFilter()
    {
        if (_categories is null || _categories.Length == 0 || NavSearchBox is null)
            return;
        string query = (NavSearchBox.Text ?? string.Empty).Trim();
        string[] tokens = query.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

        int visibleCount = 0;
        bool basicsVisible = false, gameVisible = false, deployVisible = false;
        for (int i = 0; i < _categories.Length; i++)
        {
            var button = _categories[i];
            string tag = button.Tag as string ?? string.Empty;
            string title = _categoryTexts[i].Text ?? string.Empty;
            string keywords = CategorySearchKeywords.TryGetValue(tag, out var kw) ? kw : string.Empty;
            string haystack = $"{title} {tag} {keywords}";
            bool match = tokens.Length == 0 || tokens.All(token => haystack.Contains(token, StringComparison.OrdinalIgnoreCase));
            button.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
            if (!match) continue;
            visibleCount++;
            if (i <= 5) basicsVisible = true;
            else if (i <= 11) gameVisible = true;
            else deployVisible = true;
        }

        CategoryGroupBasics.Visibility = basicsVisible ? Visibility.Visible : Visibility.Collapsed;
        CategoryGroupGame.Visibility = gameVisible ? Visibility.Visible : Visibility.Collapsed;
        CategoryGroupDeploy.Visibility = deployVisible ? Visibility.Visible : Visibility.Collapsed;
        if (NavSearchEmptyText is not null)
            NavSearchEmptyText.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private int FirstVisibleCategoryIndex()
    {
        for (int i = 0; i < _categories.Length; i++)
            if (_categories[i].Visibility == Visibility.Visible)
                return i;
        return -1;
    }

    private int FindAdjacentVisibleCategory(int current, int direction, bool wrap)
    {
        if (_categories.Length == 0) return -1;
        int idx = current;
        for (int step = 0; step < _categories.Length; step++)
        {
            idx += direction;
            if (wrap)
            {
                idx = (idx + _categories.Length) % _categories.Length;
            }
            else if (idx < 0 || idx >= _categories.Length)
            {
                return -1;
            }
            if (_categories[idx].Visibility == Visibility.Visible)
                return idx;
        }
        return -1;
    }
}
