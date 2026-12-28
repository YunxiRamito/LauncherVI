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
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _noticeDispatcher =
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private int _noticeGeneration;
    private event EventHandler<string>? NotificationSoundRequested;

    private bool NotificationsActive => IsLoaded && _isOpen && !_isClosing &&
        NotificationsScrollViewer.Visibility == Visibility.Visible;

    private Control[] NotificationStops() => _noticeControls.Where(c => c.IsLoaded && c.IsEnabled && c.IsTabStop &&
        c.ActualHeight > 0 && c.Visibility == Visibility.Visible).ToArray();

    private void RefreshNotifications() => _noticeDispatcher.TryEnqueue(() =>
    {
        if (NotificationsActive) BuildNotifications();
    });

    private void BuildNotifications()
    {
        int generation = ++_noticeGeneration;
        bool Current() => generation == _noticeGeneration && NotificationsActive;
        foreach (var button in _noticeControls.OfType<Button>()) _focusFrost.Detach(button);
        _noticeControls.Clear();
        _noticeAvailability.Clear();
        NotificationsContent.Children.Clear();
        var preferences = LauncherRuntime.Settings.Notifications;
        var client = LauncherInfoWindowClient.Current;
        string lang = _launcherText?.Language ?? "zh-CN";
        void Save()
        {
            LauncherRuntime.Save();
            foreach (var update in _noticeAvailability) update();
            client?.Pump();
        }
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
        Grid Row(Panel parent, string label, string help = "")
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
            return row;
        }
        ToggleSwitch Toggle(Grid row, string key, string label, bool initial, Action<bool> set, Func<bool>? enabled = null)
        {
            var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, IsOn = initial,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(toggle, 2);
            AutomationProperties.SetName(toggle, label);
            AutomationProperties.SetAutomationId(toggle, "Notice." + key);
            row.Children.Add(toggle);
            _noticeControls.Add(toggle);
            toggle.Toggled += (_, _) =>
            {
                if (!Current() || !toggle.IsLoaded) return;
                NotificationSoundRequested?.Invoke(this, "toggle");
                set(toggle.IsOn);
                Save();
            };
            if (enabled != null) _noticeAvailability.Add(() => toggle.IsEnabled = enabled());
            return toggle;
        }
        void Option(Panel panel, string key, bool initial, Action<bool> set, string? help = null, Func<bool>? enabled = null)
            => Toggle(Row(panel, _text(key), help == null ? "" : _text(help)), key, _text(key), initial, set, enabled);

        StackPanel Expand(Panel panel, string key, string label, bool group)
        {
            var children = new StackPanel { Spacing = 5, Margin = new Thickness(12, 2, 0, 2),
                Visibility = _noticeExpanded.Contains(key) ? Visibility.Visible : Visibility.Collapsed };
            var row = Row(panel, "");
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
                CornerRadius = new CornerRadius(6),
                MinHeight = 36,
                Padding = new Thickness(4, 4, 8, 4),
                Content = content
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
            if (group) Toggle(row, key, label, preferences.Switches.GetValueOrDefault(key, true),
                value => preferences.Switches[key] = value, () => preferences.Enabled);
            panel.Children.Add(children);
            return children;
        }

        var master = Card();
        Option(master, "noticeEnabled", preferences.Enabled, v => preferences.Enabled = v);
#if DEBUG
        var test = ActionButton(_text("noticeTest"), () =>
            client?.Enqueue("test.general", _text("notifications"), _text("noticeTestText")));
        AutomationProperties.SetAutomationId(test, "Notice.Test");
        _noticeAvailability.Add(() => test.IsEnabled = preferences.Enabled && !preferences.Quiet);
        master.Children.Add(test);
#endif

        Heading("noticeQuiet");
        var quiet = Card();
        Option(quiet, "noticeQuietMode", preferences.Quiet, v => preferences.Quiet = v, "noticeQuietHelp");
        Option(quiet, "noticeFullscreen", preferences.AvoidFullscreen, v => preferences.AvoidFullscreen = v, "noticeFullscreenHelp");
        Option(quiet, "noticeFullscreenSound", preferences.FullscreenMentions, v => preferences.FullscreenMentions = v,
            enabled: () => preferences.AvoidFullscreen && preferences.MentionSound);
        Option(quiet, "noticePrivate", preferences.PrivateMentions, v => preferences.PrivateMentions = v);

        Heading("noticeRingtones");
        var sound = Card();
        var volume = Row(sound, _text("noticeVolume"));
        var percent = new TextBlock { Text = preferences.Volume + "%", Style = (Style)Resources["AppearanceLabelStyle"],
            VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(percent, 1);
        volume.Children.Add(percent);
        var messagePreview = ActionButton(_text("noticePreview"), () => client?.Preview("message"), preview: true);
        AutomationProperties.SetAutomationId(messagePreview, "Notice.Preview.noticeSound");
        AutomationProperties.SetName(messagePreview, _text("noticeRingtones") + " · " + _text("noticePreview"));
        Grid.SetColumn(messagePreview, 2);
        volume.Children.Add(messagePreview);
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = preferences.Volume, StepFrequency = 1 };
        AutomationProperties.SetName(slider, _text("noticeVolume"));
        AutomationProperties.SetAutomationId(slider, "Notice.Volume");
        var saveVolume = DispatcherQueue.CreateTimer();
        saveVolume.Interval = TimeSpan.FromMilliseconds(240);
        saveVolume.IsRepeating = false;
        saveVolume.Tick += (_, _) => LauncherRuntime.Save();
        slider.Unloaded += (_, _) => { if (saveVolume.IsRunning) { saveVolume.Stop(); LauncherRuntime.Save(); } };
        slider.ValueChanged += (_, e) =>
        {
            if (!Current() || !slider.IsLoaded) return;
            SliderProgressSoundRequested?.Invoke(this, EventArgs.Empty);
            preferences.Volume = (int)e.NewValue;
            percent.Text = preferences.Volume + "%";
            saveVolume.Stop();
            saveVolume.Start();
        };
        _noticeControls.Add(slider);
        sound.Children.Add(slider);
        void Sound(string key, string tone, bool initial, Action<bool> set)
        {
            var row = Row(sound, _text(key));
#if DEBUG
            if (tone == "scout")
            {
                var play = ActionButton(_text("noticePreview"), () => client?.Preview(tone), preview: true);
                AutomationProperties.SetAutomationId(play, "Notice.Preview." + key);
                AutomationProperties.SetName(play, _text(key) + " · " + _text("noticePreview"));
                Grid.SetColumn(play, 1);
                row.Children.Add(play);
            }
#endif
            Toggle(row, key, _text(key), initial, set);
        }
        Sound("noticeSound", "message", preferences.MessageSound, v => preferences.MessageSound = v);
        Sound("noticeMentionSound", "message", preferences.MentionSound, v => preferences.MentionSound = v);
        Sound("noticeScoutSound", "scout", preferences.ScoutSound, v => preferences.ScoutSound = v);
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

        void Child(StackPanel panel, string group, string key, string label, bool defaultOn, string help = "") =>
            Toggle(Row(panel, label, help), key, label, preferences.Switches.GetValueOrDefault(key, defaultOn),
                value => preferences.Switches[key] = value,
                () => (panel == aiCard || _noticeExpanded.Contains(group)) &&
                    preferences.Enabled && preferences.Switches.GetValueOrDefault(group, true));

        Child(aiCard, "ai", LauncherInfoWindowClient.AiReplyId, _text("notice.ai.reply"), true, _text("noticeAiReplyHelp"));
        foreach (var (group, keys) in new[] { ("account","welcome denied timeout failure center"), ("mention","direct all"),
            ("directory","missing exe ambiguous archives"), ("game","retry"), ("nvidia","success failure"),
            ("ports","available check failure done"), ("launcher","check reinstall failure"), ("scout","progress success failure") })
        {
            var panel = Expand(Card(), group, _text(group == "account" ? "noticeAccount" : "notice." + group), true);
            foreach (string id in keys.Split(' '))
                Child(panel, group, group + "." + id, _text("notice." + group + "." + id), true);
        }
        foreach (var group in PluginNotifications.Snapshot()
            .Select(pair => (Pair: pair, Dot: pair.Key.LastIndexOf('.')))
            .Where(item => item.Dot > 0 && item.Dot < item.Pair.Key.Length - 1)
            .GroupBy(item => item.Pair.Key[..item.Dot], item => item.Pair))
        {
            var panel = Expand(Card(), group.Key, group.First().Value.Group, true);
            foreach (var (key, entry) in group)
                Child(panel, group.Key, key, entry.Names?.GetValueOrDefault(lang) ??
                    (entry.Name.Length == 0 ? _text("noticeGeneral") : entry.Name), entry.Enabled,
                    entry.Descriptions?.GetValueOrDefault(lang) ?? entry.Description);
        }
        foreach (var update in _noticeAvailability) update();
        LauncherCornerStyle.Sweep(NotificationsContent);
    }
}
