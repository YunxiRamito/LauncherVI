using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml.Automation.Peers;
using System.Globalization;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

internal enum PortProfileFirstLaunchAction
{
    SaveAndLaunch,
    OpenFullSettings,
    AskAi,
    SkipAndLaunch,
}

internal sealed record PortProfileFirstLaunchResult(
    PortProfileFirstLaunchAction Action,
    int SavedCount,
    string? SaveWarning = null);

internal static class PortProfileFirstLaunchDialog
{
    internal static async Task<PortProfileFirstLaunchResult> ShowAsync(
        XamlRoot root,
        string repo,
        PortLaunchProfile profile,
        LauncherSettings settings,
        LauncherText text,
        LauncherDialogTheme theme,
        DispatcherQueue dispatcher,
        CancellationToken token,
        Action<ContentDialog>? attachBackSound = null,
        string? installDir = null, string build = "", bool manualTrigger = false, bool reduceMotion = false)
    {
        token.ThrowIfCancellationRequested();

        string locale = text.Language;
        var options = profile.AllOptions().DistinctBy(o => o.Key).ToArray();
        PortIniDocument? settingsIni = profile.Storage.SettingsIni is not null
            ? LauncherPortIniStore.LoadSettings(profile, installDir: installDir)
            : null;
        ControlsIniDocument? controlsIni = profile.Storage.ControlsIni is not null
            ? LauncherControlsIni.Load(profile, installDir: installDir)
            : null;
        IReadOnlyDictionary<string, string> storedValues = settings.PortProfileValuesFor(repo);

        var draftValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (PortProfileOption opt in profile.AllOptions())
        {
            if (string.Equals(opt.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                continue;
            draftValues[opt.Key] = LauncherPortProfiles.ResolveEffectiveValue(
                profile, opt, storedValues, settingsIni, controlsIni);
        }
        var editedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var titleBrush = new SolidColorBrush(theme.Title);
        var mutedBrush = new SolidColorBrush(theme.Muted);
        var accentBrush = new SolidColorBrush(theme.Accent);
        var accentFill = new SolidColorBrush(theme.ControlAccent);
        var onAccentBrush = new SolidColorBrush(theme.OnAccent);
        string T(string zh, string hant, string en, string ja) => locale switch
        {
            "en" => en, "ja" => ja, "zh-Hant" => hant, _ => zh
        };
        bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        var command = new SolidColorBrush(highContrast ? theme.Surface : LauncherControlFill.Rest(theme.IsDark));
        var commandStroke = new SolidColorBrush(highContrast ? theme.Line : LauncherControlFill.Stroke(theme.IsDark));
        var line = new SolidColorBrush(theme.Line);
        var corner = new CornerRadius(theme.Rounded ? 6 : 0);
        var panel = new StackPanel { Spacing = 12 };
        var list = new StackPanel { Spacing = 5 };
        AutomationProperties.SetAutomationId(list, "FirstLaunchOptionsList");
        TextBlock Label(string value, Brush color, double size = 13) => new()
        {
            Text = value, FontSize = size, Foreground = color, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var status = Label("", mutedBrush);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        panel.Children.Add(Label(repo + "  ·  " + build, titleBrush));
        panel.Children.Add(status);
        var scroll = LauncherDialog.Scroll(list, Math.Clamp(root.Size.Height - 285, 88, 320));
        panel.Children.Add(scroll);
        var actions = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        panel.Children.Add(actions);
        var dialog = LauncherDialog.Create(root, theme,
            manualTrigger
                ? T("建议画质", "建議畫質", "Graphics recommendations", "おすすめの画質")
                : T("首次启动 · 建议画质", "首次啟動 · 建議畫質", "First launch · Graphics recommendations", "初回起動 · おすすめの画質"),
            panel, defaultButton: ContentDialogButton.None);
        double width = Math.Clamp(root.Size.Width - 56, 240, 660);
        dialog.Resources["ContentDialogMinWidth"] = width;
        dialog.Resources["ContentDialogMaxWidth"] = width;
        AutomationProperties.SetAutomationId(dialog, "PortProfileFirstLaunchDialog");
        attachBackSound?.Invoke(dialog);
        var action = PortProfileFirstLaunchAction.SkipAndLaunch;
        bool explicitChoice = false;
        bool hasRecommendation = false;
        Button MakeButton(string id, string caption, bool primary = false)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                MinWidth = 0, MinHeight = 36, Padding = new Thickness(6, 6, 6, 6),
                HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = corner,
                Background = primary ? accentFill : command, BorderBrush = primary ? accentFill : commandStroke,
                Foreground = primary ? onAccentBrush : titleBrush, FocusVisualPrimaryBrush = accentBrush
            };
            AutomationProperties.SetAutomationId(button, id);
            AutomationProperties.SetName(button, caption);
            return button;
        }
        Button ActionButton(string id, string caption, PortProfileFirstLaunchAction next)
        {
            var button = MakeButton(id, caption, next == PortProfileFirstLaunchAction.SaveAndLaunch);
            button.Click += (_, _) =>
            {
                explicitChoice = true;
                action = next;
                dialog.Hide();
            };
            actions.Children.Add(button);
            return button;
        }
        var apply = ActionButton("GraphicsApply", T("应用建议画质", "套用建議畫質", "Apply settings", "推奨画質を適用"), PortProfileFirstLaunchAction.SaveAndLaunch);
        apply.IsEnabled = false;
        AskAiButton? ask = null;
        if (!manualTrigger)
        {
            ask = AskAiButton.ForDialog(text, theme, reduceMotion, graphics: true);
            AutomationProperties.SetAutomationId(ask, "GraphicsAskAi");
            ask.HorizontalAlignment = HorizontalAlignment.Stretch;
            ask.MinHeight = 36;
            ask.Padding = new Thickness(6, 4, 6, 4);
            ask.Click += (_, _) =>
            {
                if (!LauncherAuth.IsSignedIn) return;
                explicitChoice = true;
                action = PortProfileFirstLaunchAction.AskAi;
                dialog.Hide();
            };
            actions.Children.Add(ask);
        }
        void RefreshAskAi()
        {
            if (ask is null) return;
            ask.IsEnabled = LauncherAuth.IsSignedIn;
            AutomationProperties.SetHelpText(ask, LauncherOnlineStatus.AccountsDisabled ? text.Get("aiIpDisabled") :
                ask.IsEnabled ? text.Get("aiAskGraphicsHint") : T("登录后可用", "登入後可用", "Sign in to ask AI", "ログインが必要です"));
        }
        void RouteChanged() => dispatcher.TryEnqueue(() => RefreshAskAi());
        RefreshAskAi();
        if (!manualTrigger)
            ActionButton("GraphicsCustomize", T("自行修改", "自行修改", "Customize", "自分で設定"), PortProfileFirstLaunchAction.OpenFullSettings);
        ActionButton("GraphicsSkip",
            manualTrigger ? T("关闭", "關閉", "Close", "閉じる") : T("忽略", "忽略", "Ignore", "スキップ"),
            PortProfileFirstLaunchAction.SkipAndLaunch);
        int buttonCount = actions.Children.Count;
        void Layout(double available)
        {
            int columns = available < 540 ? Math.Min(2, buttonCount) : buttonCount;
            scroll.MaxHeight = Math.Clamp(root.Size.Height - (columns <= 2 ? 334 : 285), 80, 320);
            if (actions.ColumnDefinitions.Count == columns) return;
            actions.ColumnDefinitions.Clear();
            actions.RowDefinitions.Clear();
            for (int i = 0; i < columns; i++) actions.ColumnDefinitions.Add(new ColumnDefinition());
            int rows = (buttonCount + columns - 1) / columns;
            for (int i = 0; i < rows; i++) actions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < buttonCount; i++)
            {
                var button = (Button)actions.Children[i];
                Grid.SetColumn(button, i % columns);
                Grid.SetRow(button, i / columns);
            }
        }
        Layout(width - 48);
        actions.SizeChanged += (_, e) => Layout(e.NewSize.Width);
        string Display(PortProfileOption option, string value)
        {
            if (LauncherPortProfiles.IsBooleanKind(option.Kind))
                return LauncherPortProfiles.IsTruthy(value) ? T("开", "開", "On", "オン") : T("关", "關", "Off", "オフ");
            return option.Choices.FirstOrDefault(c => c.Value == value)?.Label(locale)
                ?? (value.Length == 0 ? T("默认", "預設", "Default", "既定") : value);
        }
        void Present(PortGraphicsAdvice advice, string gpu)
        {
            foreach (var option in options.OrderBy(o => o.Key == "upscaler_mode" ? 1 : 0))
            {
                if (GameSettingPins.PinnedValue(profile, option, storedValues) is not null ||
                    !advice.Values.TryGetValue(option.Key, out var proposed) ||
                    !LauncherPortProfiles.EvaluateCondition(option.DependsOn, key => draftValues.GetValueOrDefault(key, ""))) continue;
                string current = draftValues.GetValueOrDefault(option.Key, "");
                string proposedLabel = Display(option, proposed);
                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 6, 10, 6),
                    BorderThickness = new Thickness(1), BorderBrush = line, CornerRadius = corner };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star) });
                row.Children.Add(Label(option.Label(locale), titleBrush));
                var values = Label(current == proposed ? proposedLabel : Display(option, current) + "  →  " + proposedLabel, accentBrush);
                values.TextAlignment = TextAlignment.Right;
                Grid.SetColumn(values, 1);
                row.Children.Add(values);
                list.Children.Add(row);
                if (!string.Equals(current, proposed, StringComparison.OrdinalIgnoreCase))
                {
                    draftValues[option.Key] = proposed;
                    editedKeys.Add(option.Key);
                }
            }
            if (list.Children.Count == 0) { Unavailable(); return; }
            hasRecommendation = true;
            status.Text = gpu + "  ·  " + string.Format(CultureInfo.CurrentCulture,
                T("主站估算约 {0:0.#} FPS，目标 {1} FPS。仅列出当前版本支持的设置。",
                  "主站估算約 {0:0.#} FPS，目標 {1} FPS。僅列出目前版本支援的設定。",
                  "Site estimate {0:0.#} FPS, target {1} FPS. Only supported settings are shown.",
                  "サイトの推定値は約 {0:0.#} FPS、目標は {1} FPS です。対応する項目のみ表示します。"), advice.Fps, advice.Target);
            apply.IsEnabled = true;
        }
        void Unavailable() => status.Text = T("暂无适用的主站建议。可自行修改，或忽略并按当前设置启动。",
            "暫無適用的主站建議。可自行修改，或忽略並以目前設定啟動。",
            "No matching recommendation. Customize settings or ignore to launch with current settings.",
            "推奨設定がありません。自分で設定するか、スキップして現在の設定で起動できます。");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, LauncherOnlineStatus.NetworkToken);
        var stop = lifetime.Token;
        async Task LoadAsync()
        {
            status.Text = T("正在获取主站建议…", "正在取得主站建議…", "Checking graphics recommendations…", "推奨設定を取得中…");
            list.Children.Clear();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                string gpu = (await Task.Run(() => LauncherBenchmarkCollector.GetHardwareSpec().Gpu, timeout.Token)
                    .WaitAsync(timeout.Token))?.Trim() ?? "";
                if (gpu.Length is 0 or > 120 || gpu.Any(char.IsControl)) { Unavailable(); return; }
                string path = "https://vi.ramirinko.top/api/stats/estimate?repo=" + Uri.EscapeDataString(repo)
                    + "&gpu=" + Uri.EscapeDataString(gpu) + "&targetFps=30";
                foreach (string suffix in build.Length == 0 ? new[] { "" } : new[] { "&build=" + Uri.EscapeDataString(build), "" })
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, path + suffix);
                    var bytes = await LauncherData.RequestAsync(request, 32 * 1024, timeout.Token);
                    if (stop.IsCancellationRequested) return;
                    if (PortGraphicsAdvice.Parse(bytes, profile) is { } advice) { Present(advice, gpu); return; }
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or HttpRequestException
                or InvalidOperationException or OperationCanceledException or ArgumentException or UnauthorizedAccessException) { }
            if (!token.IsCancellationRequested && (!stop.IsCancellationRequested || LauncherOnlineStatus.ManualOffline))
                Unavailable();
        }
#if DEBUG
        if (LauncherSingleInstance.NotificationProbe && Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE") == "graphics")
            Present(PortGraphicsAdvice.Parse("""{"estimate":{"recommendation":{"avgFps":38.5,"targetFps":30,"resolution":"1080p","consoleProfile":"series-s","upscaler":"fsr-balanced","rayTracing":"off"}}}"""u8.ToArray(), profile)!, "Test GPU");
        else
#endif
        if (LauncherOnlineStatus.Current.Mode == OnlineMode.Offline) Unavailable();
        else if (settings.Telemetry.ConsentState == "accepted") _ = LoadAsync();
        else
        {
            status.Text = T("单次查询会将仓库、版本及显卡型号发送至主站，不会开启星探。",
                "單次查詢會將儲存庫、版本及顯示卡型號傳送至主站，不會開啟星探。",
                "A one-time lookup shares the repository, version and GPU model with the site. Scout stays off.",
                "リポジトリ、バージョン、GPU 名を今回のみ送信します。星探は有効になりません。");
            var lookup = MakeButton("GraphicsLookup", T("获取建议", "取得建議", "Get recommendations", "推奨設定を取得"));
            lookup.Click += async (_, _) => await LoadAsync();
            list.Children.Add(lookup);
        }
        LauncherCornerStyle.Sweep(panel, theme.Rounded);
        using var dismiss = token.Register(() => dispatcher.TryEnqueue(() =>
        {
            try { dialog.Hide(); } catch (Exception error) when (error is COMException or InvalidOperationException) { }
        }));
        ContentDialogResult? shown;
        LauncherOnlineStatus.Changed += RouteChanged;
        try { shown = await LauncherDialog.TryShowSerializedAsync(dialog, "launch"); }
        finally
        {
            LauncherOnlineStatus.Changed -= RouteChanged;
            lifetime.Cancel();
        }
        token.ThrowIfCancellationRequested();
        if (shown is null || !explicitChoice) return new(PortProfileFirstLaunchAction.SkipAndLaunch, 0);
        if (action == PortProfileFirstLaunchAction.AskAi) return new(action, 0);
        if (action == PortProfileFirstLaunchAction.SaveAndLaunch)
        {
            if (GameSettingsSession.IsRunning)
                return new(PortProfileFirstLaunchAction.OpenFullSettings, 0, text.Get("workshopPresetGameRunning"));
            var (saved, warning) = PersistEdits(repo, profile, options, draftValues, editedKeys, !manualTrigger, installDir);
            return new(warning == null ? action : PortProfileFirstLaunchAction.OpenFullSettings, saved, warning);
        }
        // Only mark prompted when the user explicitly clicked Ignore while a recommendation was actually available.
        if (!manualTrigger && action == PortProfileFirstLaunchAction.SkipAndLaunch && hasRecommendation)
        {
            if (!LauncherSettingsChanges.EditProfile(repo, _ => { }, markPrompted: true))
                return new(action, 0, string.Format(text.Get("portProfileSaveFailedFormat"), "settings.json"));
        }
        return new(action, 0);
    }

    private static bool MatchesDefault(PortProfileOption option, string value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        string def = option.DefaultValue.Trim();
        if (string.Equals(trimmed, def, StringComparison.OrdinalIgnoreCase))
            return true;
        if (LauncherPortProfiles.IsBooleanKind(option.Kind))
            return LauncherPortProfiles.IsTruthy(trimmed) == LauncherPortProfiles.IsTruthy(def);
        if (string.Equals(option.Kind, "number", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double actualNum)
            && double.TryParse(def, NumberStyles.Float, CultureInfo.InvariantCulture, out double defNum))
        {
            return Math.Abs(actualNum - defNum) < 1e-9;
        }
        return false;
    }

    private static (int SavedCount, string? Warning) PersistEdits(
        string repo,
        PortLaunchProfile profile,
        IReadOnlyList<PortProfileOption> options,
        IReadOnlyDictionary<string, string> draftValues,
        IReadOnlySet<string> editedKeys,
        bool markPrompted,
        string? installDir)
    {
        // The game or another editor may have changed the files while the recommendation was open.
        var settings = LauncherRuntime.Settings;
        var changes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        PortIniDocument? settingsIni = null;
        ControlsIniDocument? controlsIni = null;
        int iniEdits = 0;
        int controlsEdits = 0;
        int savedCount = 0;

        foreach (PortProfileOption option in options)
        {
            if (!editedKeys.Contains(option.Key) ||
                GameSettingPins.PinnedValue(profile, option, settings.PortProfileValuesFor(repo)) is not null)
                continue;

            string newValue = draftValues.TryGetValue(option.Key, out string? v) ? (v ?? string.Empty).Trim() : string.Empty;
            string target = option.Target.ToLowerInvariant();
            string targetKey = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;

            if (target == "ini")
            {
                settingsIni ??= LauncherPortIniStore.LoadSettings(profile, installDir: installDir);
                PortIniStorageSpec? spec = profile.Storage.SettingsIni;
                bool elide = spec?.ElideDefault ?? true;
                string defaultKeyword = spec?.DefaultKeyword is { Length: > 0 } keyword ? keyword : option.DefaultValue;

                if (elide && (newValue.Length == 0 || MatchesDefault(option, newValue)
                              || string.Equals(newValue, defaultKeyword, StringComparison.OrdinalIgnoreCase)))
                {
                    settingsIni.Remove(option.Section, targetKey);
                }
                else
                {
                    settingsIni.SetOrElide(option.Section, targetKey, newValue, defaultKeyword, elide);
                }
                iniEdits++;
            }
            else if (target == "controls-ini")
            {
                controlsIni ??= LauncherControlsIni.Load(profile, installDir: installDir);
                bool elide = profile.Storage.ControlsIni?.ElideDefault ?? false;
                controlsIni.SetSetting(targetKey, newValue, option.Section, option.DefaultValue, elide);
                controlsEdits++;
            }
            else
            {
                bool clearToDefault = MatchesDefault(option, newValue) || (option.Nullable && newValue.Length == 0);
                changes[option.Key] = clearToDefault ? null : newValue;
            }
        }

        var warnings = new List<string>();
        if (settingsIni is not null
            && !LauncherPortIniStore.SaveSettings(profile, settingsIni, out string iniError, installDir: installDir))
        {
            warnings.Add($"settings.ini: {iniError}");
        }
        else savedCount += iniEdits;
        if (controlsIni is not null
            && !LauncherControlsIni.Save(profile, controlsIni, out string controlsError, installDir: installDir))
        {
            warnings.Add($"controls.ini: {controlsError}");
        }

        else savedCount += controlsEdits;
        bool remember = markPrompted && warnings.Count == 0;
        if (changes.Count != 0 || remember)
        {
            if (LauncherSettingsChanges.EditProfile(repo, draft =>
            {
                foreach (var (key, value) in changes) draft.SetPortProfileValue(repo, key, value);
            }, markPrompted: remember))
                savedCount += changes.Count;
            else warnings.Add("settings.json");
        }
        string? warning = warnings.Count > 0 ? string.Join("; ", warnings) : null;
        return (savedCount, warning);
    }
}
