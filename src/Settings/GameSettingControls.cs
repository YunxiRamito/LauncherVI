using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>Shared by the full editor and the quick panel. A pin never edits the game's INI.</summary>
internal static class GameSettingControls
{
    private sealed record Override(string Label, Action? Remove, bool Selected = false);
    internal sealed record PinControl(Button Button, Action Refresh);

    internal static bool ReadOnly(PortProfileOption option) =>
        GameSettingsSession.IsRunning && option.Target is "ini" or "sidecar-ini";

    internal static bool Save(string repo, Action change)
    {
        var settings = LauncherRuntime.Settings;
        var previous = new Dictionary<string, string>(settings.PortProfileValuesFor(repo), StringComparer.OrdinalIgnoreCase);
        bool hadWorkaround = settings.Launch.Rdna4DisableUpscalerRepos.Contains(repo);
        var extra = settings.EffectiveParamsFor(repo).ExtraSets.Select(e => (Entry: e, e.Enabled)).ToArray();
        change();
        if (LauncherSettingsStore.Save(settings)) return true;
        if (hadWorkaround) settings.Launch.Rdna4DisableUpscalerRepos.Add(repo);
        settings.ClearPortProfileValues(repo);
        foreach (var (key, value) in previous)
            settings.SetPortProfileValue(repo, key, value);
        foreach (var (entry, enabled) in extra)
            entry.Enabled = enabled;
        return false;
    }

    internal static bool? EditPin(string repo, PortLaunchProfile profile, PortProfileOption option, string value)
    {
        var settings = LauncherRuntime.Settings;
        if (GameSettingPins.PinnedValue(profile, option, settings.PortProfileValuesFor(repo)) is null)
            return null;
        return Save(repo, () => GameSettingPins.SetPin(settings, repo, profile, option,
            GameSettingPins.CanPinValue(profile, option, value) ? value : null));
    }

    internal static FrameworkElement Attach(FrameworkElement heading, string repo, PortLaunchProfile profile,
        PortProfileOption option, string label, Func<string, string> text, Func<string> current,
        Style style, Brush accent, Brush muted, bool animate, Func<bool> active, Action<bool> changed,
        out PinControl control)
    {
        var grid = new Grid { ColumnSpacing = 3 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(heading);
        var button = new Button
        {
            Style = style, Padding = new Thickness(4), MinWidth = 28, MinHeight = 28,
            BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new FontIcon { FontSize = 14, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") }
        };
        Grid.SetColumn(button, 1);
        grid.Children.Add(button);
        if (animate) LauncherButtonMotion.AttachFade(button);
        var pin = button;
        void Update()
        {
            string value = current();
            bool pinned = GameSettingPins.PinnedValue(profile, option, LauncherRuntime.Settings.PortProfileValuesFor(repo)) is not null;
            bool valid = pinned || GameSettingPins.CanPinValue(profile, option, value);
            string tip = text(pinned ? "gamePinRelease" : valid ? "gamePinAction" : "gamePinPick");
            pin.IsEnabled = valid && !GameSettingsSession.IsRunning;
            if (pin.Content is FontIcon icon)
            {
                icon.Glyph = pinned ? "\uE72E" : "\uE785"; // Segoe Fluent Icons: Lock / Unlock
                icon.Foreground = pinned ? accent : muted;
            }
            ToolTipService.SetToolTip(pin, tip);
            AutomationProperties.SetName(pin, $"{label} · {tip}");
            AutomationProperties.SetItemStatus(pin, pinned ? text("workshopPresetPinned") : "");
        }
        control = new PinControl(pin, Update);
        Update();
        pin.Click += (_, _) =>
        {
            if (!active() || GameSettingsSession.IsRunning || !pin.IsLoaded) return;
            var settings = LauncherRuntime.Settings;
            bool remove = GameSettingPins.PinnedValue(profile, option, settings.PortProfileValuesFor(repo)) is not null;
            string? value = remove ? null : current();
            if (value != null && !GameSettingPins.CanPinValue(profile, option, value)) return;
            changed(Save(repo, () => GameSettingPins.SetPin(settings, repo, profile, option, value)));
        };
        return grid;
    }

    private static List<Override> Sources(string repo, PortLaunchProfile profile, string locale, Func<string, string> text)
    {
        var items = new List<Override>();
        var settings = LauncherRuntime.Settings;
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
                () => GameSettingPins.SetPin(settings, repo, profile, option, null), true));
        }
        if (keys.Count == 0) return items;
        if (settings.Launch.Rdna4DisableUpscalerRepos.Contains(repo))
            items.Add(new($"AMD RDNA 4 · LARP_UPSCALER · {text("gamePinCompat")}",
                () => settings.Launch.Rdna4DisableUpscalerRepos.Remove(repo)));
        if (profile.FindOption("disableUpscalerEnv") is { TargetKey: "LARP_UPSCALER" } workaround
            && stored.TryGetValue(workaround.Key, out string? enabled) && LauncherPortProfiles.IsTruthy(enabled))
            items.Add(new($"{workaround.Label(locale)} · {text("gamePinCompat")}",
                () => settings.SetPortProfileValue(repo, workaround.Key, null)));
        foreach (var entry in parameters.ExtraSets.Where(e => e.Enabled && keys.Contains(e.Name.Trim())))
        {
            string source = text(settings.HasRepoParamsOverride(repo) ? "gamePinUser" : "gamePinGlobal");
            items.Add(new($"{entry.Name} · {source}", () => entry.Enabled = false));
        }
        foreach (string key in keys)
        {
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 })
                items.Add(new($"{key} · {text("gamePinSystem")}", null));
        }
        return items;
    }

    internal static void Summary(TextBlock note, Button manage, TextBlock badge, string repo, PortLaunchProfile profile,
        string locale, Func<string, string> text)
    {
        int count = Sources(repo, profile, locale, text).Count;
        bool same = GameSettingsSession.IsRunning && string.Equals(repo, GameSettingsSession.Repo, StringComparison.OrdinalIgnoreCase);
        var lines = new List<string>();
        if (same && GameSettingsSession.SafeMode) lines.Add(text("gamePinSafe"));
        else if (same && GameSettingsSession.Recovery) lines.Add(text("gamePinRecovery"));
        if (GameSettingsSession.IsRunning && profile.Storage.SettingsIni is not null) lines.Add(text("gamePinRunning"));

        if (same && GameSettingsSession.Overrides.Count > 0 && !GameSettingsSession.SafeMode)
        {
            var names = profile.AllOptions().Where(o => GameSettingPins.CanPin(profile, o)
                && GameSettingsSession.Overrides.ContainsKey(GameSettingPins.EnvKey(profile, o)))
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
        manage.IsEnabled = !GameSettingsSession.IsRunning;
    }

    internal static async Task<bool?> ManageAsync(XamlRoot root, LauncherDialogTheme theme, string repo,
        PortLaunchProfile profile, string locale, Func<string, string> text, Func<bool> active)
    {
        var items = Sources(repo, profile, locale, text);
        if (items.Count == 0 || GameSettingsSession.IsRunning) return null;
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(LauncherDialog.Text(text("gamePinBody"), theme));
        var checks = new List<(CheckBox Check, Action Remove)>();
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
            !active() || GameSettingsSession.IsRunning) return null;
        return Save(repo, () =>
        {
            foreach (var (check, remove) in checks)
                if (check.IsChecked == true) remove();
        });
    }
}
