using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private async Task ShowWelcomeAsync()
    {
        if (_closed || Root.XamlRoot is not { } root)
            return;
        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

        CheckBox Choice(string id, string key, bool enabled)
        {
            var choice = new CheckBox
            {
                Content = new TextBlock { Text = _text.Get(key), TextWrapping = TextWrapping.Wrap },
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
            var header = new Grid { ColumnSpacing = 12 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.Children.Add(new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Glyph = glyph, FontSize = 22, Foreground = new SolidColorBrush(theme.Accent),
            });
            var title = new TextBlock
            {
                Text = _text.Get(titleKey), FontWeight = FontWeights.SemiBold, FontSize = 18,
                Foreground = new SolidColorBrush(theme.Title), TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetColumn(title, 1);
            header.Children.Add(title);
            var body = new StackPanel { Spacing = 12, Padding = new Thickness(0, 4, 12, 4) };
            body.Children.Add(header);
            body.Children.Add(details);
            if (choice is not null)
                body.Children.Add(choice);
            var page = LauncherDialog.Scroll(body, Math.Clamp(root.Size.Height - 240, 140, 380));
            page.RenderTransform = new TranslateTransform();
            page.Visibility = Visibility.Collapsed;
            return page;
        }

        var themeText = installed ? "themeStoreInstalled" :
            canInstall ? "welcomeThemeDetail" : "themeStoreUnavailable";
        ScrollViewer[] pages =
        [
            Page("\uE790", "welcomeTheme", LauncherDialog.Text(_text.Get(themeText), theme), install),
            Page("\uE8BD", "pluginsDanmakuName", LauncherDialog.Text(_text.Get("welcomeDanmakuDetail"), theme), danmaku),
            Page("\uE734", "scoutTitle", CreateScoutInformation(theme, scout)),
            Page("\uE8B7", "welcomeDirectory", CreateWelcomeDirectoryPage(theme)),
        ];
        var step = LauncherDialog.Text("", theme, fontSize: 12);
        step.Foreground = new SolidColorBrush(theme.Muted);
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
        var content = new StackPanel { Spacing = 12, Children = { step, track, host } };
        var dialog = LauncherDialog.Create(root, theme, _text.Get("welcomeTitle"), content,
            primaryButtonText: _text.Get("extraPageNext"), closeButtonText: _text.Get("welcomeSkip"));
        AutomationProperties.SetAutomationId(dialog, "LauncherWelcomeDialog");
        AttachDialogBackSound(dialog);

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
            dialog.SecondaryButtonText = index == 0 ? "" : _text.Get("back");
            dialog.PrimaryButtonText = _text.Get(index == pages.Length - 1 ? "welcomeFinish" : "extraPageNext");
            if (incoming == outgoing)
                return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && incoming.IsLoaded && incoming.Visibility == Visibility.Visible)
                    (Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(incoming) as Control)?.Focus(FocusState.Keyboard);
            });
            if (_reduceMotion)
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

        ShowPage(0);
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (_welcomeDirectoryBusy)
            {
                args.Cancel = true;
                return;
            }
            PlayThemeSound("selected");
            if (index == pages.Length - 1)
                return;
            args.Cancel = true;
            ShowPage(index + 1);
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (_welcomeDirectoryBusy)
                return;
            PlayThemeSound("back");
            if (index > 0)
                ShowPage(index - 1);
        };
        var result = await LauncherDialog.TryShowSerializedAsync(dialog, "welcome");
        transition?.Stop();
        if (_closed || result is null)
            return;

        bool confirmed = result == ContentDialogResult.Primary && index == pages.Length - 1;
        bool consent = confirmed && scout.IsChecked == true;
        if (confirmed)
            ApplyWelcomeDirectory();
        // Skipping must never turn a manual opt-out back into a network connection.
        SetWelcomeDanmakuEnabled(danmaku.IsChecked == true && (confirmed || WelcomeDanmakuDefault));
        LauncherRuntime.Settings.WelcomePending = false;
        PreferencesPane.SetStarScoutConsent(consent);
        // This persists the welcome decision synchronously, before network requests start.
        var sync = SetStarScoutChoiceAsync(consent, initialPrompt: true);
        if (confirmed && canInstall && install.IsChecked == true)
            await InstallWelcomeThemeAsync();
        await sync;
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
