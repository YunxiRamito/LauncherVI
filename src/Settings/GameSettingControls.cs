using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>Shared by the full editor and the quick panel. A pin never edits the game's INI.</summary>
internal sealed class GameSettingControls(WindowSettings access)
{
    private sealed record Override(string Label, Action<LauncherSettings>? Remove, bool Selected = false);
    internal sealed record PinControl(Button Button, Action Refresh);

    internal bool ReadOnly(PortProfileOption option) =>
        access.Game.IsRunning && option.Target is "ini" or "sidecar-ini";

    internal bool? EditPin(string repo, PortLaunchProfile profile, PortProfileOption option, string value)
    {
        var settings = access.Current;
        if (GameSettingPins.PinnedValue(profile, option, settings.PortProfileValuesFor(repo)) is null)
            return null;
        return access.Profiles.EditProfile(repo, draft => GameSettingPins.SetPin(draft, repo, profile, option,
            GameSettingPins.CanPinValue(profile, option, value) ? value : null));
    }

    internal static string TextOr(Func<string, string> text, string key, string locale, string zh, string hant, string en, string ja)
    {
        string value = text(key);
        if (!string.Equals(value, key, StringComparison.Ordinal))
            return value;
        return locale switch
        {
            "zh-Hant" => hant,
            "en" => en,
            "ja" => ja,
            _ => zh,
        };
    }

    internal (string Label, bool IsOverride, bool IsReadOnly) DescribeControlState(
        string repo, PortLaunchProfile profile, PortProfileOption option, string locale, Func<string, string> text)
    {
        if (ReadOnly(option))
            return (TextOr(text, "gamePinBadgeReadOnly", locale, "运行中只读", "執行中唯讀", "Read-only", "実行中読取専用"), false, true);

        var settings = access.Current;
        var stored = settings.PortProfileValuesFor(repo);
        if (GameSettingPins.CanPin(profile, option))
        {
            string envKey = GameSettingPins.EnvKey(profile, option);
            var parameters = settings.EffectiveParamsFor(repo);
            if (parameters.ExtraSets.Any(e => e.Enabled && string.Equals(e.Name.Trim(), envKey, StringComparison.OrdinalIgnoreCase)))
                return (TextOr(text, "gamePinBadgeExtraSet", locale, "额外开关覆盖", "額外開關覆蓋", "Extra switch", "追加スイッチ上書き"), true, false);

            if (envKey == GameSettingPins.Rdna4UpscalerKey(profile) &&
                (LauncherLarpLaunch.Rdna4Enabled(repo, settings.Launch.Rdna4DisableUpscalerRepos)
                    || EnabledWorkaround(profile, stored)?.TargetKey == envKey))
                return (TextOr(text, "gamePinBadgeCompat", locale, "兼容覆盖", "相容覆蓋", "Compat override", "互換上書き"), true, false);

            if (GameSettingPins.PinnedValue(profile, option, stored) is not null)
                return (TextOr(text, "gamePinBadgeLocked", locale, "已锁定", "已鎖定", "Locked", "ロック中"), true, false);

            if (Environment.GetEnvironmentVariable(envKey) is { Length: > 0 })
                return (TextOr(text, "gamePinBadgeSystemEnv", locale, "系统环境变量", "系統環境變數", "System env", "システム環境変数"), true, false);
        }
        return (string.Empty, false, false);
    }

    internal FrameworkElement Attach(FrameworkElement heading, string repo, PortLaunchProfile profile,
        PortProfileOption option, string label, Func<string, string> text, Func<string> current,
        Style style, Brush accent, Brush muted, bool animate, Func<bool> active, Action<bool> changed,
        out PinControl control, string locale = "zh-CN", Action? manageOverrides = null)
    {
        var grid = new Grid { ColumnSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(heading);
        var sourceBadge = new Button
        {
            Style = style,
            Padding = new Thickness(6, 2, 6, 2),
            MinWidth = 0,
            MinHeight = 22,
            FontSize = 10.5,
            BorderThickness = new Thickness(1),
            BorderBrush = accent,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        Grid.SetColumn(sourceBadge, 1);
        grid.Children.Add(sourceBadge);
        var button = new Button
        {
            Style = style, Padding = new Thickness(4), MinWidth = 28, MinHeight = 28,
            BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new FontIcon { FontSize = 14, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") }
        };
        Grid.SetColumn(button, 2);
        grid.Children.Add(button);
        if (animate)
        {
            LauncherButtonMotion.AttachFade(button);
            LauncherButtonMotion.AttachFade(sourceBadge);
        }
        var pin = button;
        void Update()
        {
            string value = current();
            bool pinned = GameSettingPins.PinnedValue(profile, option, access.Current.PortProfileValuesFor(repo)) is not null;
            bool valid = pinned || GameSettingPins.CanPinValue(profile, option, value);
            string tip = text(pinned ? "gamePinRelease" : valid ? "gamePinAction" : "gamePinPick");
            pin.IsEnabled = valid && !access.Game.IsRunning;
            if (pin.Content is FontIcon icon)
            {
                icon.Glyph = pinned ? "\uE72E" : "\uE785"; // Segoe Fluent Icons: Lock / Unlock
                icon.Foreground = pinned ? accent : muted;
            }
            ToolTipService.SetToolTip(pin, tip);
            AutomationProperties.SetName(pin, $"{label} · {tip}");
            AutomationProperties.SetItemStatus(pin, pinned ? text("workshopPresetPinned") : "");

            var (badgeLabel, _, isReadOnly) = DescribeControlState(repo, profile, option, locale, text);
            sourceBadge.Visibility = badgeLabel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (badgeLabel.Length > 0)
            {
                sourceBadge.Content = badgeLabel;
                sourceBadge.BorderBrush = isReadOnly ? muted : accent;
                sourceBadge.Foreground = isReadOnly ? muted : accent;
                sourceBadge.IsEnabled = !isReadOnly && !access.Game.IsRunning && (manageOverrides is not null || pinned);
                string badgeTip = isReadOnly
                    ? text("gamePinRunning")
                    : TextOr(text, "gamePinBadgeManageTip", locale,
                        "点击管理覆盖项或解除锁定", "點擊管理覆蓋項或解除鎖定",
                        "Click to manage overrides or unlock", "クリックして上書き管理またはロック解除");
                ToolTipService.SetToolTip(sourceBadge, badgeTip);
                AutomationProperties.SetName(sourceBadge, $"{label} · {badgeLabel}");
            }
        }
        control = new PinControl(pin, Update);
        Update();
        sourceBadge.Click += (_, _) =>
        {
            if (!active() || access.Game.IsRunning || !sourceBadge.IsLoaded) return;
            if (manageOverrides is not null)
            {
                manageOverrides();
                return;
            }
            var settings = access.Current;
            if (GameSettingPins.PinnedValue(profile, option, settings.PortProfileValuesFor(repo)) is not null)
                changed(access.Profiles.EditProfile(repo, draft => GameSettingPins.SetPin(draft, repo, profile, option, null)));
        };
        pin.Click += (_, _) =>
        {
            if (!active() || access.Game.IsRunning || !pin.IsLoaded) return;
            var settings = access.Current;
            bool remove = GameSettingPins.PinnedValue(profile, option, settings.PortProfileValuesFor(repo)) is not null;
            string? value = remove ? null : current();
            if (value != null && !GameSettingPins.CanPinValue(profile, option, value)) return;
            changed(access.Profiles.EditProfile(repo, draft => GameSettingPins.SetPin(draft, repo, profile, option, value)));
        };
        return grid;
    }

    private static PortProfileOption? EnabledWorkaround(PortLaunchProfile profile, IReadOnlyDictionary<string, string> stored) =>
        profile.FindOption(LauncherLarpLaunch.DisableUpscalerProfileKey) is { Target: "env" } option &&
        option.TargetKey == GameSettingPins.Rdna4UpscalerKey(profile) &&
        stored.TryGetValue(option.Key, out var value) && LauncherPortProfiles.IsTruthy(value) ? option : null;

    private List<Override> Sources(string repo, PortLaunchProfile profile, string locale, Func<string, string> text)
    {
        var items = new List<Override>();
        var settings = access.Current;
        var stored = settings.PortProfileValuesFor(repo);
        var parameters = settings.EffectiveParamsFor(repo);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in profile.AllOptions().DistinctBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!GameSettingPins.CanPin(profile, option)) continue;
            string key = GameSettingPins.EnvKey(profile, option);
            keys.Add(key);
            if (GameSettingPins.PinnedValue(profile, option, stored) is not { } value) continue;
            string display = option.Choices.FirstOrDefault(c => c.Value == value)?.Label(locale) ?? value;
            items.Add(new($"{option.Label(locale)} · {display}",
                draft => GameSettingPins.SetPin(draft, repo, profile, option, null), true));
        }
        if (keys.Count == 0) return items;
        if (LauncherLarpLaunch.Rdna4Enabled(repo, settings.Launch.Rdna4DisableUpscalerRepos)
            && GameSettingPins.Rdna4UpscalerKey(profile) is { } upscaler)
            items.Add(new($"AMD RDNA 4 · {upscaler} · {text("gamePinCompat")}",
                draft => draft.Launch.Rdna4DisableUpscalerRepos.Remove(repo)));
        if (EnabledWorkaround(profile, stored) is { } workaround)
            items.Add(new($"{workaround.Label(locale)} · {text("gamePinCompat")}",
                draft => draft.SetPortProfileValue(repo, workaround.Key, null)));
        foreach (var entry in parameters.ExtraSets.Where(e => e.Enabled && keys.Contains(e.Name.Trim())))
        {
            string source = text(settings.HasRepoParamsOverride(repo) ? "gamePinUser" : "gamePinGlobal");
            items.Add(new($"{entry.Name} · {source}", draft =>
            {
                foreach (var item in draft.EffectiveParamsFor(repo).ExtraSets)
                    if (item.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase) && item.Value == entry.Value)
                        item.Enabled = false;
            }));
        }
        foreach (string key in keys)
        {
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 })
                items.Add(new($"{key} · {text("gamePinSystem")}", null));
        }
        return items;
    }

    internal int ActiveOverrideCount(string repo, PortLaunchProfile profile, string locale, Func<string, string> text) =>
        Sources(repo, profile, locale, text).Count;

    internal void Summary(TextBlock note, Button manage, TextBlock badge, string repo, PortLaunchProfile profile,
        string locale, Func<string, string> text, string? settingsFileName = null)
    {
        int count = Sources(repo, profile, locale, text).Count;
        bool same = access.Game.IsRunning && string.Equals(repo, access.Game.Repo, StringComparison.OrdinalIgnoreCase);
        var lines = new List<string>();
        if (same && access.Game.SafeMode) lines.Add(text("gamePinSafe"));
        else if (same && access.Game.Recovery) lines.Add(text("gamePinRecovery"));
        if (access.Game.IsRunning && profile.Storage.SettingsIni is not null) lines.Add(text("gamePinRunning"));
        else if (!access.Game.IsRunning && !string.IsNullOrWhiteSpace(settingsFileName))
        {
            string modeSummary = count > 0
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    TextOr(text, "portProfileSummaryIniLocked", locale,
                        "当前直写 {0} · 已锁定/覆盖 {1} 项（游戏内无法修改）",
                        "目前直寫 {0} · 已鎖定/覆蓋 {1} 項（遊戲內無法修改）",
                        "Writing directly to {0} · {1} locked/overridden (cannot be changed in-game)",
                        "{0} へ直接保存 · {1} 件をロック/上書き中（ゲーム内で変更不可）"),
                    settingsFileName, count)
                : string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    TextOr(text, "portProfileSummaryIniSync", locale,
                        "当前直写 {0} · 与游戏内设置双向同步",
                        "目前直寫 {0} · 與遊戲內設定雙向同步",
                        "Writing directly to {0} · Synced both ways with in-game settings",
                        "{0} へ直接保存 · ゲーム内設定と双方向同期"),
                    settingsFileName);
            lines.Add(modeSummary);
        }
        else if (!access.Game.IsRunning && profile.Storage.SettingsIni is null)
        {
            lines.Add(TextOr(text, "portProfileSummaryLauncher", locale,
                "当前保存至启动器配置 · 下次启动游戏时生效",
                "目前儲存至啟動器設定 · 下次啟動遊戲時生效",
                "Saved in launcher settings · Applies on next game launch",
                "ランチャー設定に保存 · 次回のゲーム起動時に適用"));
        }

        if (same && access.Game.Overrides.Count > 0 && !access.Game.SafeMode)
        {
            var names = profile.AllOptions().Where(o => GameSettingPins.CanPin(profile, o)
                && access.Game.Overrides.ContainsKey(GameSettingPins.EnvKey(profile, o)))
                .Select(o => o.Label(locale)).Distinct().ToArray();
            if (names.Length > 0) lines.Add(text("gamePinRuntime") + " · " + string.Join(", ", names));
        }
        note.Text = string.Join(Environment.NewLine, lines);
        note.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        badge.Text = count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        string tooltip = string.Format(text("gamePinManage"), count);
        AutomationProperties.SetName(manage, tooltip);
        ToolTipService.SetToolTip(manage, tooltip + Environment.NewLine + text("gamePinShare"));
        manage.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        manage.IsEnabled = !access.Game.IsRunning;
    }

    internal async Task<bool?> ManageAsync(XamlRoot root, LauncherDialogTheme theme, string repo,
        PortLaunchProfile profile, string locale, Func<string, string> text, Func<bool> active)
    {
        var items = Sources(repo, profile, locale, text);
        if (items.Count == 0 || access.Game.IsRunning) return null;
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(LauncherDialog.Text(text("gamePinBody"), theme));
        bool independent = access.Current.HasRepoParamsOverride(repo);
        var checks = new List<(CheckBox Check, Action<LauncherSettings> Remove)>();
        foreach (var item in items)
        {
            var label = LauncherDialog.Text(item.Label, theme);
            if (item.Remove is null) { body.Children.Add(label); continue; }
            label.IsTextSelectionEnabled = false;
            var box = new CheckBox { Content = label, IsChecked = item.Selected, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(box, item.Label);
            body.Children.Add(box);
            checks.Add((box, item.Remove));
        }
        var dialog = LauncherDialog.Create(root, theme, text("gamePinDialog"), LauncherDialog.Scroll(body),
            primaryButtonText: checks.Count == 0 ? null : text("gamePinDialog"), closeButtonText: text("cancel"),
            defaultButton: ContentDialogButton.Close);
        void Update() => dialog.IsPrimaryButtonEnabled = checks.Any(x => x.Check.IsChecked == true);
        foreach (var (check, _) in checks)
        {
            check.Checked += (_, _) => Update();
            check.Unchecked += (_, _) => Update();
        }
        Update();
        if (await LauncherDialog.ShowSerializedAsync(dialog) != ContentDialogResult.Primary ||
            !active() || access.Game.IsRunning) return null;
        var selected = checks.Where(item => item.Check.IsChecked == true).Select(item => item.Remove).ToArray();
        return access.Profiles.EditProfile(repo, draft =>
        {
            foreach (var remove in selected) remove(draft);
        }, overrideSource: independent);
    }
}
