using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private readonly List<Control> _noticeControls = [];
    private readonly HashSet<string> _noticeExpanded = [];
    private readonly List<Action> _noticeAvailability = [];
    private readonly Dictionary<string, (FrameworkElement Row, Action? Reveal)> _noticeTargets = new(StringComparer.Ordinal);
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _noticeDispatcher =
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private int _noticeGeneration;
    private Action? _flushNoticeVolume;
    private event EventHandler<string>? NotificationSoundRequested;

    private bool NotificationsActive => IsLoaded && _isOpen && !_isClosing &&
        NotificationsScrollViewer.Visibility == Visibility.Visible;

    private Control[] NotificationStops() => _noticeControls.Where(c => c.IsLoaded && c.IsEnabled && c.IsTabStop &&
        c.ActualHeight > 0 && c.Visibility == Visibility.Visible).ToArray();

    private void RefreshNotifications() => _noticeDispatcher.TryEnqueue(() =>
    {
        if (NotificationsActive) BuildNotifications();
        InvalidateSettingIndex();
    });

    // Descriptors are also consumed by search. Only the page invokes the preference accessors.
    private sealed record NoticeOption(string Key, Func<NotificationSettings, bool> Read,
        Action<NotificationSettings, bool> Write, string? Help = null, string? Tone = null,
        Func<NotificationSettings, bool>? Available = null);

    private static readonly NoticeOption[] QuietOptions =
    [
        new("noticeQuietMode", p => p.Quiet, (p, v) => p.Quiet = v, "noticeQuietHelp"),
        new("noticeFullscreen", p => p.AvoidFullscreen, (p, v) => p.AvoidFullscreen = v, "noticeFullscreenHelp"),
        new("noticeFullscreenSound", p => p.FullscreenMentions, (p, v) => p.FullscreenMentions = v,
            Available: p => p.AvoidFullscreen && p.MentionSound),
        new("noticePrivate", p => p.PrivateMentions, (p, v) => p.PrivateMentions = v)
    ];
    private static readonly NoticeOption[] SoundOptions =
    [
        new("noticeSound", p => p.MessageSound, (p, v) => p.MessageSound = v, Tone: "message"),
        new("noticeMentionSound", p => p.MentionSound, (p, v) => p.MentionSound = v, Tone: "message"),
        new("noticeScoutSound", p => p.ScoutSound, (p, v) => p.ScoutSound = v, Tone: "scout")
    ];
    private static readonly NoticeOption MasterOption = new("noticeEnabled", p => p.Enabled, (p, v) => p.Enabled = v);
    internal LauncherInfoWindowClient? NotificationClient { get; set; }
    private const string VolumeKey = "noticeVolume";
    private sealed record NoticeChannel(string Key, string Title, string Help = "", bool DefaultOn = true);
    private NoticeChannel AiReplyChannel => new(LauncherInfoWindowClient.AiReplyId, _text("notice.ai.reply"), _text("noticeAiReplyHelp"));

    private IEnumerable<(string Key, string Title, IEnumerable<NoticeChannel> Children)> NotificationGroups()
    {
        foreach (var (group, keys) in new[] { ("account","welcome denied timeout failure center"), ("mention","direct all"),
            ("directory","missing exe ambiguous archives"), ("game","retry"), ("nvidia","success failure"),
            ("ports","available check failure done"), ("launcher","check reinstall failure"), ("scout","progress success failure") })
        {
            yield return (group, _text(group == "account" ? "noticeAccount" : "notice." + group),
                keys.Split(' ').Select(id => new NoticeChannel(group + "." + id, _text("notice." + group + "." + id))));
        }
        // The registration snapshot contains channel metadata, never delivered notification content.
        string lang = _launcherText?.Language ?? "zh-CN";
        foreach (var group in (_pluginHost?.NotificationCatalog.Snapshot() ?? [])
            .Select(pair => (Pair: pair, Dot: pair.Key.LastIndexOf('.')))
            .Where(item => item.Dot > 0 && item.Dot < item.Pair.Key.Length - 1)
            .GroupBy(item => item.Pair.Key[..item.Dot], item => item.Pair))
        {
            yield return (group.Key, group.First().Value.Group, group.Select(pair =>
            {
                var entry = pair.Value;
                return new NoticeChannel(pair.Key, entry.Names?.GetValueOrDefault(lang) ??
                    (entry.Name.Length == 0 ? _text("noticeGeneral") : entry.Name),
                    entry.Descriptions?.GetValueOrDefault(lang) ?? entry.Description, entry.Enabled);
            }));
        }
    }

    private void IndexNotificationSettings(Action<string, string, string> add)
    {
        void Option(NoticeOption option, string section) =>
            add(_text(option.Key), _text(option.Help ?? section), option.Key);
        Option(MasterOption, "notifications");
        add(_text("noticeThemeSound"), _text("skinSounds"), "noticeThemeSound");
        foreach (var option in QuietOptions) Option(option, "noticeQuiet");
        add(_text(VolumeKey), _text("noticeRingtones"), VolumeKey);
        foreach (var option in SoundOptions) Option(option, "noticeRingtones");
        var ai = AiReplyChannel;
        add(ai.Title, ai.Help, ai.Key);
        foreach (var (key, title, children) in NotificationGroups())
        {
            add(title, _text("noticeCategories"), key);
            foreach (var channel in children)
                add(channel.Title, channel.Help.Length == 0 ? title : title + " · " + channel.Help, channel.Key);
        }
    }

    private FrameworkElement? FindNotificationSetting(string key)
    {
        if (!NotificationsActive || !_noticeTargets.TryGetValue(key, out var target)) return null;
        target.Reveal?.Invoke();
        return target.Row;
    }

    private void BuildNotifications()
    {
        _flushNoticeVolume?.Invoke();
        int generation = ++_noticeGeneration;
        bool Current() => generation == _noticeGeneration && NotificationsActive;
        foreach (var button in _noticeControls.OfType<Button>()) _focusFrost.Detach(button);
        _noticeControls.Clear();
        _noticeAvailability.Clear();
        _noticeTargets.Clear();
        var revealGroup = new Dictionary<Panel, Action>();
        NotificationsContent.Children.Clear();
        var preferences = _access.Current.Notifications;
        var client = NotificationClient;
        void Heading(string key)
        {
            var heading = new TextBlock
            {
                Text = _text(key), Style = (Style)Resources["AppearanceLabelStyle"], FontSize = 14,
                Margin = new Thickness(2, NotificationsContent.Children.Count == 0 ? 0 : 10, 0, 0)
            };
            AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
            NotificationsContent.Children.Add(heading);
        }

        StackPanel Card()
        {
            var panel = new StackPanel { Spacing = 8 };
            NotificationsContent.Children.Add(new Border { Style = (Style)Resources["AppearanceCardStyle"], Child = panel });
            return panel;
        }
        Button ActionButton(string label, Action action, bool preview = false)
        {
            var button = new Button { Content = label, Style = (Style)Resources["PreviewActionStyle"] };
            SetPanelControlStates(button);
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) =>
            {
                if (!Current() || !button.IsLoaded || !button.IsEnabled) return;
                if (!preview) NotificationSoundRequested?.Invoke(this, "selected");
                action();
            };
            _focusFrost.Attach(button);
            _noticeControls.Add(button);
            return button;
        }
        Grid Row(Panel parent, string label, string help = "", string? key = null)
        {
            var row = new Grid { ColumnSpacing = 8, MinHeight = 36 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(new TextBlock { Text = label, Style = (Style)Resources["AppearanceLabelStyle"] });
            if (help.Length != 0) labels.Children.Add(new TextBlock { Text = help, Style = (Style)Resources["PreviewLocationValueStyle"] });
            row.Children.Add(labels);
            parent.Children.Add(row);
            if (key != null) _noticeTargets[key] = (row, revealGroup.GetValueOrDefault(parent));
            return row;
        }
        ToggleSwitch Toggle(Grid row, string key, string label, Func<NotificationSettings, bool> read, Action<NotificationSettings, bool> set, Func<bool>? enabled = null)
        {
            var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, IsOn = read(preferences),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(toggle, 2);
            AutomationProperties.SetName(toggle, label);
            AutomationProperties.SetAutomationId(toggle, "Notice." + key);
            row.Children.Add(toggle);
            _noticeControls.Add(toggle);
            toggle.Toggled += (_, _) =>
            {
                if (!Current() || !toggle.IsLoaded) return;
                bool previous = read(preferences);
                if (toggle.IsOn == previous) return;
                if (!_access.EditNotice(preferences, read, set, previous, toggle.IsOn))
                {
                    toggle.IsOn = read(preferences);
                    return;
                }
                foreach (var update in _noticeAvailability) update();
                client?.Pump();
                NotificationSoundRequested?.Invoke(this, "toggle");
            };
            if (enabled != null) _noticeAvailability.Add(() => toggle.IsEnabled = enabled());
            return toggle;
        }
        void Option(Panel panel, NoticeOption option)
        {
            string label = _text(option.Key);
            var row = Row(panel, label, option.Help is null ? "" : _text(option.Help), option.Key);
#if DEBUG
            if (option.Tone is "scout")
            {
                var play = ActionButton(_text("noticePreview"), () => client?.Preview("scout"), preview: true);
                AutomationProperties.SetAutomationId(play, "Notice.Preview." + option.Key);
                AutomationProperties.SetName(play, label + " · " + _text("noticePreview"));
                Grid.SetColumn(play, 1);
                row.Children.Add(play);
            }
#endif
            Toggle(row, option.Key, label, option.Read, option.Write,
                option.Available == null ? null : () => option.Available(preferences));
        }

        StackPanel Expand(Panel panel, string key, string label, bool group)
        {
            var children = new StackPanel { Spacing = 5, Margin = new Thickness(12, 2, 0, 2),
                Visibility = _noticeExpanded.Contains(key) ? Visibility.Visible : Visibility.Collapsed };
            var row = Row(panel, "", key: group ? key : null);
            row.Children.Clear();
            var caret = new FontIcon { Glyph = _noticeExpanded.Contains(key) ? "\uE70E" : "\uE70D", FontSize = 12,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), VerticalAlignment = VerticalAlignment.Center };
            int transition = 0;
            children.Unloaded += (_, _) => transition++;
            async Task ChangeExpansionAsync(Button header)
            {
                int revision = ++transition;
                int pane = _animationGeneration;
                bool show = !_noticeExpanded.Contains(key);
                if (show) _noticeExpanded.Add(key); else _noticeExpanded.Remove(key);
                try
                {
                    caret.Glyph = show ? "\uE70E" : "\uE70D";
                    // The rows remain visible during fade-out. Remove them from pointer
                    // and keyboard navigation immediately, including a rapid reversal.
                    children.IsHitTestVisible = show;
                    foreach (var child in children.Children.OfType<Grid>().SelectMany(r => r.Children.OfType<Control>()))
                    {
                        if (!show && child.FocusState != FocusState.Unfocused)
                            header.Focus(FocusState.Programmatic);
                        child.IsTabStop = show;
                    }
                    // UI Automation can still activate a non-hit-testable control.
                    // Reapply the same enablement rules used after preference changes.
                    foreach (var update in _noticeAvailability) update();
                    if (show) children.Visibility = Visibility.Visible;
                    var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(children);
                    visual.StopAnimation("Opacity");
                    visual.Opacity = 1;
                    if (_reduceMotion)
                    {
                        if (!show) children.Visibility = Visibility.Collapsed;
                        return;
                    }
                    var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
                    animation.InsertKeyFrame(0, show ? 0 : 1);
                    animation.InsertKeyFrame(1, show ? 1 : 0, visual.Compositor.CreateCubicBezierEasingFunction(
                        new(.2f, .7f), new(.25f, 1)));
                    animation.Duration = TimeSpan.FromMilliseconds(145);
                    visual.StartAnimation("Opacity", animation);
                    if (show) return;
                    await Task.Delay(150);
                    if (revision != transition || pane != _animationGeneration || !Current() ||
                        !children.IsLoaded || _noticeExpanded.Contains(key)) return;
                    children.Visibility = Visibility.Collapsed;
                }
                catch (Exception error)
                {
                    System.Diagnostics.Trace.TraceWarning("Notification animation: " + error.GetType().Name);
                    if (revision == transition && Current())
                        children.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            var content = new Grid { ColumnSpacing = 9 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var title = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(title, 1);
            content.Children.Add(caret);
            content.Children.Add(title);
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = (Brush)Resources["TransparentBrush"],
                BorderThickness = new Thickness(0),
                Foreground = (Brush)Resources["TextBrush"],
                MinHeight = 36, Padding = new Thickness(4, 4, 8, 4), Content = content
            };
            void UpdateExpandName() => AutomationProperties.SetName(button,
                $"{label} · {_text(_noticeExpanded.Contains(key) ? "repositoryPickerCollapse" : "repositoryPickerExpand")}");
            UpdateExpandName();
            button.Click += (_, _) =>
            {
                if (!Current() || !button.IsLoaded) return;
                NotificationSoundRequested?.Invoke(this, "selected");
                _ = ChangeExpansionAsync(button);
                UpdateExpandName();
            };
            _focusFrost.Attach(button);
            _noticeControls.Add(button);
            AutomationProperties.SetAutomationId(button, "Notice.Expand." + key);
            row.Children.Add(button);
            if (group) Toggle(row, key, label, n => n.Switches.GetValueOrDefault(key, true),
                (n, value) => n.Switches[key] = value, () => preferences.Enabled);
            panel.Children.Add(children);
            if (group) revealGroup[children] = () =>
            {
                if (!_noticeExpanded.Contains(key)) _ = ChangeExpansionAsync(button);
                UpdateExpandName();
            };
            return children;
        }

        var master = Card();
        Option(master, MasterOption);
        string themeLabel = _text("noticeThemeSound");
        var themeRow = Row(master, themeLabel, key: "noticeThemeSound");
        var editSound = ActionButton(_text("noticeEditSound"), () =>
        {
            int index = Array.IndexOf(_categories, PersonalizationButton);
            OpenSettingResult(new SettingSearchResult(index, NavigationLabel(index), _text("skinSounds"), "",
                () => RevealSetting(ThemeKeySoundComboBox)));
        });
        AutomationProperties.SetAutomationId(editSound, "Notice.EditThemeSound");
        AutomationProperties.SetName(editSound, themeLabel + " · " + _text("noticeEditSound"));
        Grid.SetColumn(editSound, 1);
        themeRow.Children.Add(editSound);
        var themeToggle = new ToggleSwitch
        {
            OnContent = "", OffContent = "", MinWidth = 0, IsOn = _appearance.SoundMode != "off",
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(themeToggle, themeLabel);
        AutomationProperties.SetAutomationId(themeToggle, "Notice.noticeThemeSound");
        Grid.SetColumn(themeToggle, 2);
        themeRow.Children.Add(themeToggle);
        _noticeControls.Add(themeToggle);
        themeToggle.Toggled += (_, _) =>
        {
            if (!Current() || !themeToggle.IsLoaded || themeToggle.IsOn == (_appearance.SoundMode != "off")) return;
            Commit(_appearance.WithSoundEnabled(themeToggle.IsOn));
            themeToggle.IsOn = _appearance.SoundMode != "off";
            if (themeToggle.IsOn) NotificationSoundRequested?.Invoke(this, "toggle");
        };
#if DEBUG
        var test = ActionButton(_text("noticeTest"), () =>
            client?.Enqueue("test.general", _text("notifications"), _text("noticeTestText")));
        AutomationProperties.SetAutomationId(test, "Notice.Test");
        _noticeAvailability.Add(() => test.IsEnabled = preferences.Enabled && !preferences.Quiet);
        master.Children.Add(test);
#endif

        Heading("noticeQuiet");
        var quiet = Card();
        foreach (var option in QuietOptions) Option(quiet, option);

        Heading("noticeRingtones");
        var sound = Card();
        var volume = Row(sound, _text(VolumeKey), key: VolumeKey);
        var percent = new TextBlock { Text = preferences.Volume + "%", Style = (Style)Resources["AppearanceLabelStyle"] };
        percent.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(percent, 1);
        volume.Children.Add(percent);
        var messagePreview = ActionButton(_text("noticePreview"), () => client?.Preview("message"), preview: true);
        AutomationProperties.SetAutomationId(messagePreview, "Notice.Preview.noticeSound");
        AutomationProperties.SetName(messagePreview, _text("noticeRingtones") + " · " + _text("noticePreview"));
        Grid.SetColumn(messagePreview, 2);
        volume.Children.Add(messagePreview);
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = preferences.Volume, StepFrequency = 1 };
        AutomationProperties.SetName(slider, _text(VolumeKey));
        AutomationProperties.SetAutomationId(slider, "Notice.Volume");
        var saveVolume = DispatcherQueue.CreateTimer();
        saveVolume.Interval = TimeSpan.FromMilliseconds(240);
        saveVolume.IsRepeating = false;
        int? pendingFrom = null;
        void FlushVolume()
        {
            saveVolume.Stop();
            if (pendingFrom is not int previous) return;
            pendingFrom = null;
            int value = (int)slider.Value;
            if (generation == _noticeGeneration && value != previous)
                _access.EditNotice(preferences, n => n.Volume, (n, v) => n.Volume = v, previous, value);
            slider.Value = preferences.Volume;
            percent.Text = preferences.Volume + "%";
        }
        _flushNoticeVolume = FlushVolume;
        saveVolume.Tick += (_, _) => FlushVolume();
        slider.Unloaded += (_, _) => FlushVolume();
        slider.ValueChanged += (_, e) =>
        {
            if (!Current() || !slider.IsLoaded || (pendingFrom == null && e.NewValue == preferences.Volume)) return;
            SliderProgressSoundRequested?.Invoke(this, EventArgs.Empty);
            pendingFrom ??= preferences.Volume;
            percent.Text = (int)e.NewValue + "%";
            saveVolume.Stop();
            saveVolume.Start();
        };
        _noticeControls.Add(slider);
        sound.Children.Add(slider);
        _noticeTargets[VolumeKey] = (slider, null);
        foreach (var option in SoundOptions) Option(sound, option);
#if DEBUG
        var tracks = Expand(sound, "tracks", _text("noticeTracks"), false);
        for (int i = 1; i <= 10; i++)
        {
            string tone = "track" + i;
            string rarity = i <= 5 ? "noticeCommon" : i <= 8 ? "noticeRare" : "noticeUltra";
            string rate = i <= 5 ? "19%" : i <= 8 ? "≈1.33%" : "0.5%";
            string label = string.Format(_text("noticeTrack"), i, _text(rarity)) + " · " + rate;
            var row = Row(tracks, label);
            var play = ActionButton(_text("noticePreview"), () => client?.Preview(tone), preview: true);
            AutomationProperties.SetAutomationId(play, "Notice.Preview." + tone);
            _noticeAvailability.Add(() => play.IsEnabled = _noticeExpanded.Contains("tracks"));
            AutomationProperties.SetName(play, label);
            Grid.SetColumn(play, 2);
            row.Children.Add(play);
        }
#endif
        Heading("noticeCategories");
        var aiCard = Card();
        void Child(StackPanel panel, string group, NoticeChannel channel) =>
            Toggle(Row(panel, channel.Title, channel.Help, channel.Key), channel.Key, channel.Title,
                n => n.Switches.GetValueOrDefault(channel.Key, channel.DefaultOn),
                (n, value) => n.Switches[channel.Key] = value,
                () => (panel == aiCard || _noticeExpanded.Contains(group)) &&
                    preferences.Enabled && preferences.Switches.GetValueOrDefault(group, true));

        Child(aiCard, "ai", AiReplyChannel);
        foreach (var (group, title, channels) in NotificationGroups())
        {
            var panel = Expand(Card(), group, title, true);
            foreach (var channel in channels) Child(panel, group, channel);
        }
        foreach (var update in _noticeAvailability) update();
        LauncherCornerStyle.Sweep(NotificationsContent);
    }
}
