using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.System;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private async Task ShowWelcomeAsync()
    {
        if (_closed || Root.XamlRoot is null)
            return;
        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

        CheckBox Choice(string id, string key, bool enabled)
        {
            var choice = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = _text.Get(key), TextWrapping = TextWrapping.Wrap,
                    FontSize = 15, FontWeight = FontWeights.SemiBold,
                },
                IsChecked = enabled,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(choice, id);
            AutomationProperties.SetName(choice, _text.Get(key));
            choice.Click += (_, _) => PlayThemeSound("toggle");
            return choice;
        }

        var install = Choice("WelcomeTheme", "welcomeThemeInstall", false);
        bool installed = _installedThemePacks.Any(pack => pack.Id == LauncherThemeDefaults.ThemeId);
        bool canInstall = _themePackStore is not null && !_themeStoreUnavailable && !installed;
        install.IsEnabled = canInstall;
        var danmaku = Choice("WelcomeDanmaku", "welcomeDanmakuEnable", WelcomeDanmakuDefault);
        var scout = Choice("WelcomeStarScout", "welcomeScoutJoin", false);

        ScrollViewer Page(string glyph, string titleKey, FrameworkElement details, CheckBox? choice = null)
        {
            var header = new Grid { ColumnSpacing = 16 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var icon = new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Glyph = glyph, FontSize = 28, Foreground = new SolidColorBrush(theme.Accent),
            };
            var tile = new Border
            {
                Child = icon, Width = 56, Height = 56, Background = new SolidColorBrush(_palette.AccentSoft),
            };
            LauncherCornerStyle.Apply(tile, Border.CornerRadiusProperty, new CornerRadius(14), theme.Rounded);
            header.Children.Add(tile);
            var title = new TextBlock
            {
                Text = _text.Get(titleKey), FontWeight = FontWeights.SemiBold, FontSize = 28,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(theme.Title), TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetColumn(title, 1);
            header.Children.Add(title);
            var body = new StackPanel
            {
                MaxWidth = 680, Spacing = 20, Padding = new Thickness(8, 12, 16, 12),
                VerticalAlignment = VerticalAlignment.Center,
            };
            body.Children.Add(header);
            body.Children.Add(details);
            if (choice is not null)
                body.Children.Add(choice);
            var page = new ScrollViewer
            {
                Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center, IsTabStop = false,
            };
            page.RenderTransform = new TranslateTransform();
            page.Visibility = Visibility.Collapsed;
            return page;
        }

        var themeText = installed ? "themeStoreInstalled" :
            canInstall ? "welcomeThemeDetail" : "themeStoreUnavailable";
        ScrollViewer[] pages =
        [
            Page("\uE790", "welcomeTheme", LauncherDialog.Text(_text.Get(themeText), theme, fontSize: 16), install),
            Page("\uE8BD", "pluginsDanmakuName", LauncherDialog.Text(_text.Get("welcomeDanmakuDetail"), theme, fontSize: 16), danmaku),
            Page("\uE734", "scoutTitle", CreateScoutInformation(theme, scout)),
            Page("\uE8B7", "welcomeDirectory", CreateWelcomeDirectoryPage(theme)),
        ];
        var step = new TextBlock
        {
            FontSize = 14, Foreground = new SolidColorBrush(theme.Muted),
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetAutomationId(step, "WelcomeStep");
        var fill = new ScaleTransform { ScaleX = 1d / pages.Length };
        var track = new Border
        {
            Height = 3, Background = new SolidColorBrush(theme.Line),
            Child = new Border { Background = new SolidColorBrush(theme.Accent), RenderTransform = fill },
        };
        var host = new Grid();
        foreach (var page in pages)
            host.Children.Add(page);
        var back = WelcomeButton("WelcomeBack", "back", false);
        var nextButton = WelcomeButton("WelcomeNext", "extraPageNext", true);
        var skip = WelcomeButton("WelcomeSkip", "welcomeSkip", false);
        var content = BuildWelcomeSurface(theme, step, track, host, skip, back, nextButton);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        int index = 0;
        Storyboard? transition = null;
        void ShowPage(int next)
        {
            var outgoing = pages[index];
            var incoming = pages[next];
            double direction = next > index ? 1 : -1;
            double from = (index + 1d) / pages.Length;
            transition?.Stop();
            foreach (var page in pages)
                page.Visibility = page == incoming ? Visibility.Visible : Visibility.Collapsed;
            incoming.IsEnabled = true;
            index = next;
            step.Text = string.Format(_text.Get("welcomeStep"), index + 1, pages.Length);
            fill.ScaleX = (index + 1d) / pages.Length;
            back.Visibility = index == 0 ? Visibility.Collapsed : Visibility.Visible;
            nextButton.Content = _text.Get(index == pages.Length - 1 ? "welcomeFinish" : "extraPageNext");
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && !completion.Task.IsCompleted && incoming.IsLoaded && incoming.Visibility == Visibility.Visible)
                    (FocusManager.FindFirstFocusableElement(incoming) as Control ?? nextButton).Focus(FocusState.Programmatic);
            });
            if (incoming == outgoing || _reduceMotion || _appearance.MotionEffects == AppearanceMotionEffects.Speed)
                return;

            // Keep the previous page visible just for its fade-out, without leaving focusable
            // controls behind. Rapid Back/Next clicks supersede the unfinished transition.
            var animation = new Storyboard();
            transition = animation;
            outgoing.Visibility = Visibility.Visible;
            outgoing.IsEnabled = false;
            void Tween(DependencyObject target, string property, double start, double end, int duration)
            {
                var frames = new DoubleAnimationUsingKeyFrames();
                frames.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = start });
                frames.KeyFrames.Add(new SplineDoubleKeyFrame
                {
                    Value = end, KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(duration)),
                    KeySpline = new KeySpline { ControlPoint1 = new Point(.22, 1), ControlPoint2 = new Point(.36, 1) },
                });
                Storyboard.SetTarget(frames, target);
                Storyboard.SetTargetProperty(frames, property);
                animation.Children.Add(frames);
            }
            Tween(fill, "ScaleX", from, fill.ScaleX, 240);
            Tween(outgoing, "Opacity", 1, 0, 110);
            Tween(outgoing.RenderTransform, "X", 0, -12 * direction, 140);
            Tween(incoming, "Opacity", 0, 1, 200);
            Tween(incoming.RenderTransform, "X", 24 * direction, 0, 240);
            animation.Completed += (_, _) =>
            {
                if (transition != animation)
                    return;
                outgoing.Visibility = Visibility.Collapsed;
                animation.Stop();
                transition = null;
            };
            animation.Begin();
        }

        void Next()
        {
            if (_welcomeDirectoryBusy || completion.Task.IsCompleted)
                return;
            PlayThemeSound("selected");
            if (index == pages.Length - 1)
                completion.TrySetResult(true);
            else
                ShowPage(index + 1);
        }
        void Previous()
        {
            if (_welcomeDirectoryBusy || completion.Task.IsCompleted || index == 0)
                return;
            PlayThemeSound("back");
            ShowPage(index - 1);
        }
        void Skip()
        {
            if (!_welcomeDirectoryBusy && completion.TrySetResult(false))
                PlayThemeSound("back");
        }
        nextButton.Click += (_, _) => Next();
        back.Click += (_, _) => Previous();
        skip.Click += (_, _) => Skip();
        content.PreviewKeyDown += (_, args) =>
        {
            if (args.Handled || args.Key is not (VirtualKey.Escape or VirtualKey.Back or VirtualKey.Enter))
                return;
            if (args.Key == VirtualKey.Enter && FocusManager.GetFocusedElement(content.XamlRoot) is Button)
                return; // Native button activation, including the directory picker.
            args.Handled = true;
            if (args.KeyStatus.WasKeyDown)
                return;
            if (args.Key == VirtualKey.Enter)
                Next();
            else if (index > 0)
                Previous();
            else
                Skip();
        };
        WelcomeHost.Children.Add(content);
        ShowPage(0);
        bool motion = !_reduceMotion && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        if (motion)
            AnimateEntrance(content, TimeSpan.Zero);
        bool confirmed = await completion.Task.WaitAsync(_lifetime.Token);
        transition?.Stop();
        if (_closed)
            return;
        content.IsHitTestVisible = false;
        nextButton.IsEnabled = back.IsEnabled = skip.IsEnabled = false;
        pages[index].IsEnabled = false;
        bool consent = confirmed && scout.IsChecked == true;
        if (confirmed)
            ApplyWelcomeDirectory();
        // Skipping must never turn a manual opt-out back into a network connection.
        SetWelcomeDanmakuEnabled(danmaku.IsChecked == true && (confirmed || WelcomeDanmakuDefault));
        LauncherRuntime.Settings.WelcomePending = false;
        PreferencesPane.SetStarScoutConsent(consent);
        // This persists the welcome decision synchronously, before network requests start.
        _ = StartupStepAsync("scout-choice", SetStarScoutChoiceAsync(consent, initialPrompt: true));
        if (confirmed && canInstall && install.IsChecked == true)
            await InstallWelcomeThemeAsync();
        if (!_closed && motion)
        {
            var fade = new DoubleAnimationUsingKeyFrames();
            fade.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                Value = 0, KeyTime = TimeSpan.FromMilliseconds(170),
                KeySpline = new KeySpline { ControlPoint1 = new Point(.4, 0), ControlPoint2 = new Point(.8, .3) },
            });
            Storyboard.SetTarget(fade, content);
            Storyboard.SetTargetProperty(fade, "Opacity");
            var exit = new Storyboard { Children = { fade } };
            exit.Begin();
            await Task.Delay(180, _lifetime.Token);
        }
    }

    private Button WelcomeButton(string id, string key, bool primary)
    {
        var button = new Button
        {
            Content = _text.Get(key), MinHeight = 40, Padding = new Thickness(20, 8, 20, 8),
            Template = (ControlTemplate)Root.Resources[primary ? "LaunchButtonTemplate" : "SolidSurfaceButtonTemplate"],
            Background = (Brush)Root.Resources[primary ? "AccentBrush" : "SurfaceBrush"],
            BorderBrush = (Brush)Root.Resources[primary ? "LaunchBorderBrush" : "LineBrush"],
            Foreground = (Brush)Root.Resources[primary ? "AccentLabelBrush" : "TextBrush"],
            BorderThickness = new Thickness(1), FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
        };
        AutomationProperties.SetAutomationId(button, id);
        LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(8));
        return button;
    }

    private Grid BuildWelcomeSurface(LauncherDialogTheme theme, TextBlock step, Border track,
        Grid pages, Button skip, Button back, Button next)
    {
        var background = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        background.GradientStops.Add(new GradientStop
        {
            Color = LauncherPalette.Mix(_palette.Background, theme.Accent, _highContrast ? 0 : .13),
            Offset = 0,
        });
        background.GradientStops.Add(new GradientStop { Color = _palette.Background, Offset = .62 });
        var surface = new Grid { Background = background, TabFocusNavigation = KeyboardNavigationMode.Cycle };
        var layout = new Grid { MaxWidth = 840 };
        surface.Children.Add(layout);
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = _text.Get("welcomeTitle"), FontSize = 18, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(theme.Title),
        });
        Grid.SetColumn(step, 1);
        header.Children.Add(step);
        layout.Children.Add(header);
        Grid.SetRow(track, 1);
        layout.Children.Add(track);
        Grid.SetRow(pages, 2);
        layout.Children.Add(pages);

        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        skip.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(back, 1);
        Grid.SetColumn(next, 2);
        footer.Children.Add(skip);
        footer.Children.Add(back);
        footer.Children.Add(next);
        Grid.SetRow(footer, 3);
        layout.Children.Add(footer);
        void Fit(double width, double height)
        {
            bool compact = width < 660 || height < 460;
            layout.Margin = new Thickness(compact ? 20 : 48, compact ? 14 : 34,
                compact ? 20 : 48, compact ? 16 : 32);
            layout.RowSpacing = compact ? 10 : 18;
            skip.Padding = back.Padding = next.Padding = new Thickness(compact ? 10 : 22, 8, compact ? 10 : 22, 8);
        }
        Fit(WelcomeHost.ActualWidth, WelcomeHost.ActualHeight);
        surface.SizeChanged += (_, args) => Fit(args.NewSize.Width, args.NewSize.Height);
        return surface;
    }

    private async Task InstallWelcomeThemeAsync()
    {
        if (_closed || Root.XamlRoot is not { } root || _themePackStore is not { } store)
            return;
        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var status = LauncherDialog.Text(_text.Get("themeStoreLoading"), theme);
        var bar = new ProgressBar { IsIndeterminate = true, Minimum = 0, Maximum = 100 };
        var body = new StackPanel { Spacing = 12, Children = { status, bar } };
        var dialog = LauncherDialog.Create(root, theme, _text.Get("welcomeTheme"), body,
            closeButtonText: _text.Get("cancel"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "WelcomeThemeDownload");
        AttachDialogBackSound(dialog);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        bool finished = false;
        var progress = new Progress<LauncherThemeDownloadProgress>(p =>
        {
            if (_closed || finished || cancel.IsCancellationRequested || p.Total <= 0)
                return;
            bar.IsIndeterminate = false;
            bar.Value = Math.Clamp(100d * p.Received / p.Total, 0, 100);
            status.Text = p.Received == p.Total ? _text.Get("themePackInstalling") :
                string.Format(_text.Get("updateDialogDownloadingFormat"), (int)bar.Value);
        });

        async Task DownloadAsync()
        {
            try
            {
                var client = new LauncherThemeCatalogClient(LauncherHttpAccess.Client);
                await LauncherThemeDefaults.InstallFirstThemeAsync(client, store,
                    Path.Combine(LauncherPaths.CacheDir, "theme-packs"), progress, cancel.Token);
                finished = true;
                if (_closed)
                    return;
                ApplyThemePackStoreChange();
                if (!cancel.IsCancellationRequested)
                {
                    PreferencesPane.ThemeStoreSetActiveRequested(LauncherThemeDefaults.ThemeId);
                    dialog.Hide();
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception error) when (IsThemeStoreError(error) || error is InvalidDataException or
                InvalidOperationException or LauncherThemeCatalogException or LauncherThemeDownloadException)
            {
                finished = true;
                if (_closed || cancel.IsCancellationRequested)
                    return;
                LauncherLog.Write("themes", $"Welcome theme installation failed ({error.GetType().Name}).");
                bar.Visibility = Visibility.Collapsed;
                status.Text = _text.Get(error switch
                {
                    LauncherThemePackSpaceException => "themePackNoSpace",
                    LauncherThemeDownloadException { Failure: LauncherThemeDownloadFailure.HashMismatch or
                        LauncherThemeDownloadFailure.SizeMismatch } => "themeStoreVerifyFailed",
                    _ => "welcomeThemeFailed"
                });
                dialog.CloseButtonText = _text.Get("close");
            }
        }

        Task download = Task.CompletedTask;
        dialog.Opened += (_, _) => download = DownloadAsync();
        dialog.Closing += (_, _) => cancel.Cancel();
        await LauncherDialog.TryShowSerializedAsync(dialog, "themes");
        cancel.Cancel();
        await download;
    }
}
