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
        var theme = LauncherDialogTheme.FromPalette(_shellPalette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

        CheckBox Choice(string id, string key, bool isChecked)
        {
            var choice = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = _text.Get(key), TextWrapping = TextWrapping.Wrap,
                    FontSize = 14,
                },
                IsChecked = isChecked,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            if (!_highContrast)
            {
                foreach (var (state, brush) in new[]
                {
                    ("", "AccentBrush"), ("PointerOver", "LaunchHoverBrush"), ("Pressed", "LaunchPressedBrush"),
                })
                {
                    var accent = (Brush)Root.Resources[brush];
                    choice.Resources["CheckBoxCheckBackgroundStrokeUnchecked" + state] = accent;
                    choice.Resources["CheckBoxCheckBackgroundStrokeChecked" + state] = accent;
                    choice.Resources["CheckBoxCheckBackgroundFillChecked" + state] = accent;
                    choice.Resources["CheckBoxCheckGlyphForegroundChecked" + state] = Root.Resources["AccentLabelBrush"];
                    choice.Resources["CheckBoxForeground" + state] = Root.Resources["TextBrush"];
                }
            }
            AutomationProperties.SetAutomationId(choice, id);
            AutomationProperties.SetName(choice, _text.Get(key));
            return choice;
        }

        var scoutChoice = new WelcomeScoutChoice();
        var scout = Choice("WelcomeStarScout", "welcomeScoutJoin", scoutChoice.Selected);

        var steps = new List<(string Id, string Title, ScrollViewer Page)>();
        void AddPage(string id, string titleKey, FrameworkElement details, CheckBox? choice = null)
        {
            var body = new StackPanel
            {
                Spacing = 14, Padding = new Thickness(0, 0, 0, 12),
            };
            body.Children.Add(details);
            if (choice is not null)
                body.Children.Add(WelcomeChoiceCard(choice, theme));
            var page = new ScrollViewer
            {
                Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top, IsTabStop = false,
            };
            page.RenderTransform = new TranslateTransform();
            page.Visibility = Visibility.Collapsed;
            steps.Add((id, _text.Get(titleKey), page));
        }

        // Freeze this run's sequence before recording any visits. Marking the first
        // page seen must not renumber later steps or change the Back destination.
        if (WelcomeShowTheme)
            AddPage("theme", "welcomeTheme", _themePackStore is null || _themeStoreUnavailable
                ? LauncherDialog.Text(_text.Get("themeStoreUnavailable"), theme with { Text = theme.Muted })
                : CreateWelcomeThemePicker(theme));
        if (WelcomeShowScout)
            AddPage("scout", "scoutTitle", CreateScoutInformation(theme, scout));
        if (WelcomeShowDirectory)
            AddPage("directory", "welcomeDirectory", CreateWelcomeDirectoryPage(theme));
        if (steps.Count == 0)
            return;

        var pages = steps.Select(s => s.Page).ToArray();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var title = new TextBlock
        {
            FontSize = 32, FontFamily = LaunchLabel.FontFamily, FontWeight = LaunchLabel.FontWeight,
            CharacterSpacing = LaunchLabel.CharacterSpacing, TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(theme.Title),
        };
        AutomationProperties.SetAutomationId(title, "WelcomePageTitle");
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        AutomationProperties.SetLiveSetting(title, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var step = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Visibility = pages.Length > 1 ? Visibility.Visible : Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(step, "WelcomeStep");
        var dots = new Border[pages.Length];
        for (int i = 0; i < dots.Length; i++)
        {
            dots[i] = new Border { Height = 8, Width = 8, CornerRadius = new CornerRadius(4) };
            step.Children.Add(dots[i]);
        }
        // Title and body share one stationary column. A short directory hint or
        // long disclosure can no longer recenter either the text or the title.
        var progress = new TextBlock
        {
            FontSize = 12, Foreground = new SolidColorBrush(theme.Muted),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var wordmark = _highContrast ? LaunchLabel.FontFamily : DisplayFace(RepositoryColors.Display);
        var brand = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "Launcher", FontSize = 19, FontFamily = wordmark, Foreground = new SolidColorBrush(theme.Title) },
                new TextBlock { Text = "VI", Margin = new Thickness(5, 0, 0, 0), FontSize = 19, FontFamily = wordmark, Foreground = new SolidColorBrush(theme.Accent) },
                new TextBlock
                {
                    Text = "  ·  " + _text.Get(LauncherRuntime.Settings.WelcomePending ? "welcomeSetupLabel" : "welcomeUpgradeLabel"),
                    FontSize = 13, Foreground = new SolidColorBrush(theme.Muted), VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
        var indicator = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, Visibility = step.Visibility, Children = { step, progress },
        };
        var masthead = new Grid
        {
            MinHeight = 32,
            Children = { brand, indicator },
        };
        var header = new StackPanel { Spacing = 16, Children = { masthead, title } };
        var host = new Grid { RowSpacing = 12 };
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        host.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        host.Children.Add(header);
        // Clip only the moving pages. The header and the footer stay outside this viewport.
        var viewport = new Grid();
        viewport.SizeChanged += (_, args) => viewport.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height),
        };
        Grid.SetRow(viewport, 1);
        host.Children.Add(viewport);
        foreach (var page in pages)
            viewport.Children.Add(page);
        var back = WelcomeButton("WelcomeBack", "back", false);
        var nextButton = WelcomeButton("WelcomeNext", "extraPageNext", true);
        var skip = WelcomeButton("WelcomeSkip", "welcomeSkip", false);
        var content = BuildWelcomeSurface(theme, host, skip, back, nextButton);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        int index = 0;
        bool JoiningScout() => steps[index].Id == "scout" && scoutChoice.Selected;
        void UpdateNextLabel() => nextButton.Content = _text.Get(JoiningScout() ? "scoutAccept"
            : index == pages.Length - 1 ? "welcomeFinish" : "extraPageNext");
        void ScoutChanged(object sender, RoutedEventArgs args)
        {
            scoutChoice.SetSelected(scout.IsChecked == true);
            UpdateNextLabel();
        }
        scout.Checked += ScoutChanged;
        scout.Unchecked += ScoutChanged;

        Storyboard? transition = null;
        void ShowPage(int next)
        {
            var outgoing = pages[index];
            var incoming = pages[next];
            double direction = next > index ? 1 : -1;
            int previous = index;
            bool animate = incoming != outgoing && !_reduceMotion && viewport.ActualWidth > 0;
            transition?.Stop();
            transition = null;
            foreach (var page in pages)
                page.Visibility = page == incoming || (animate && page == outgoing)
                    ? Visibility.Visible : Visibility.Collapsed;
            incoming.IsEnabled = true;
            index = next;
            if (index != previous && steps[index].Id == "scout")
                scoutChoice.EnterPage(Environment.TickCount64);
            title.Text = steps[index].Title;
            progress.Text = $"{index + 1} / {pages.Length}";
            AutomationProperties.SetName(step, string.Format(_text.Get("welcomeStep"), index + 1, pages.Length));
            for (int i = 0; i < dots.Length; i++)
            {
                dots[i].Width = i == index ? 24 : 8;
                dots[i].Background = new SolidColorBrush(i == index ? theme.Accent : theme.Muted);
                dots[i].Opacity = i == index ? 1 : i < index ? .55 : .3;
            }
            back.Visibility = index == 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateNextLabel();
            visited.Add(steps[index].Id);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && !completion.Task.IsCompleted && incoming.IsLoaded && incoming.Visibility == Visibility.Visible)
                    (FocusManager.FindFirstFocusableElement(incoming) as Control ?? nextButton).Focus(FocusState.Programmatic);
            });
            if (!animate)
                return;

            // The two pages travel together, a gutter apart. Their text never overlaps.
            int duration = _appearance.MotionEffects == AppearanceMotionEffects.Speed ? 250 : 400;
            double travel = (viewport.ActualWidth + 20) * direction;
            var animation = new Storyboard();
            transition = animation;
            outgoing.IsEnabled = false;
            void Tween(DependencyObject target, string property, double start, double end, int duration)
            {
                var frames = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = property == "Width" };
                frames.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = start });
                frames.KeyFrames.Add(new SplineDoubleKeyFrame
                {
                    Value = end, KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(duration)),
                    KeySpline = new KeySpline { ControlPoint1 = new Point(.28, .08), ControlPoint2 = new Point(.2, 1) },
                });
                Storyboard.SetTarget(frames, target);
                Storyboard.SetTargetProperty(frames, property);
                animation.Children.Add(frames);
            }
            Tween(dots[previous], "Width", 24, 8, duration);
            Tween(dots[index], "Width", 8, 24, duration);
            Tween(outgoing.RenderTransform, "X", 0, -travel, duration);
            Tween(incoming.RenderTransform, "X", travel, 0, duration);
            Tween(outgoing, "Opacity", 1, .45, duration);
            Tween(incoming, "Opacity", .65, 1, duration);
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

        bool skipConfirming = false;
        void Next()
        {
            if (_welcomeDirectoryBusy || skipConfirming || completion.Task.IsCompleted)
                return;
            if (steps[index].Id == "scout" && (transition is not null || !scoutChoice.TryContinue(Environment.TickCount64)))
                return;
            // 仅在用户主动推进离开当前页或完成向导时才标记该页已看，避免误关窗/误操作直接永久消掉未看页。
            MarkWelcomePageSeen(steps[index].Id);
            PlayThemeSound("selected");
            if (index == pages.Length - 1)
                completion.TrySetResult(true);
            else
                ShowPage(index + 1);
        }
        void Previous()
        {
            if (_welcomeDirectoryBusy || skipConfirming || completion.Task.IsCompleted || index == 0)
                return;
            PlayThemeSound("back");
            ShowPage(index - 1);
        }
        async Task SkipAsync()
        {
            if (_welcomeDirectoryBusy || skipConfirming || completion.Task.IsCompleted)
                return;
            bool hasUnseenImportant = index < pages.Length - 1 || steps[index].Id == "directory";
            if (hasUnseenImportant && Root.XamlRoot is { } dialogRoot)
            {
                skipConfirming = true;
                try
                {
                    var confirm = LauncherDialog.Create(
                        dialogRoot,
                        theme,
                        TextOrFallback("welcomeSkipConfirmTitle", "跳过首次引导？"),
                        LauncherDialog.Text(
                            TextOrFallback("welcomeSkipConfirmBody", "仍有未完成的引导步骤（如游戏目录或主题选择）。确定跳过并直接进入主页吗？后续仍可在「设置」中配置。"),
                            theme),
                        primaryButtonText: TextOrFallback("welcomeSkipConfirmAction", "跳过引导"),
                        closeButtonText: _text.Get("cancel"),
                        defaultButton: ContentDialogButton.Close);
                    AttachDialogBackSound(confirm);
                    if (await LauncherDialog.ShowSerializedAsync(confirm, "ui") != ContentDialogResult.Primary)
                        return;
                }
                finally
                {
                    skipConfirming = false;
                }
            }
            if (!_closed && !_welcomeDirectoryBusy && completion.TrySetResult(false))
                PlayThemeSound("back");
        }
        nextButton.Click += (_, _) => Next();
        back.Click += (_, _) => Previous();
        skip.Click += (_, _) => _ = SkipAsync();
        content.PreviewKeyDown += (_, args) =>
        {
            if (args.Handled || skipConfirming || args.Key is not (VirtualKey.Escape or VirtualKey.Back or VirtualKey.Enter))
                return;
            if (args.KeyStatus.WasKeyDown)
            {
                args.Handled = true;
                return;
            }
            if (args.Key == VirtualKey.Enter &&
                (JoiningScout() || FocusManager.GetFocusedElement(content.XamlRoot) is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase))
                return; // Joining requires activation of the explicitly labelled button.
            if (args.Key == VirtualKey.Back)
            {
                // 退格键仅用于回退上一页，首页不再误触发跳过整套向导。
                if (index > 0)
                {
                    args.Handled = true;
                    Previous();
                }
                return;
            }
            args.Handled = true;
            if (args.Key == VirtualKey.Enter)
                Next();
            else if (index > 0)
                Previous();
            else
                _ = SkipAsync();
        };
        AutomationProperties.SetName(content, _text.Get("welcomeTitle"));
        WelcomeHost.Children.Add(content);
        ShowPage(0);
        bool motion = !_reduceMotion && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        if (motion)
            AnimateEntrance(content, TimeSpan.Zero);
        bool confirmed;
        try { confirmed = await completion.Task.WaitAsync(_lifetime.Token); }
        finally { StopWelcomeThemePicker(); }
        transition?.Stop();
        if (_closed)
            return;
        content.IsHitTestVisible = false;
        nextButton.IsEnabled = back.IsEnabled = skip.IsEnabled = false;
        pages[index].IsEnabled = false;
        if (confirmed && visited.Contains("directory"))
            ApplyWelcomeDirectory();
        CompleteWelcomePages();
        if (visited.Contains("scout"))
        {
            bool consent = scoutChoice.Accepted(confirmed);
            PreferencesPane.SetStarScoutConsent(consent);
            // This persists the welcome decision synchronously, before network requests start.
            _ = StartupStepAsync("scout-choice", SetStarScoutChoiceAsync(consent, initialPrompt: true));
        }
        if (confirmed && visited.Contains("theme") && LauncherThemeSupport.IsSupported && !_themeStoreUnavailable)
            await InstallWelcomeThemesAsync();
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

    private Border WelcomeSettingCard(FrameworkElement child, LauncherDialogTheme theme)
    {
        var card = new Border
        {
            Child = child, Padding = new Thickness(16, 12, 16, 12),
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(theme.Line),
            Background = new SolidColorBrush(theme.Surface),
        };
        LauncherCornerStyle.Apply(card, Border.CornerRadiusProperty, new CornerRadius(8), theme.Rounded);
        return card;
    }

    private Border WelcomeChoiceCard(CheckBox choice, LauncherDialogTheme theme)
    {
        var card = WelcomeSettingCard(choice, theme);
        var normal = card.Background;
        var selected = new SolidColorBrush(_shellPalette.AccentSoft);
        void Refresh() => card.Background = choice.IsChecked == true ? selected : normal;
        Refresh();
        choice.Checked += (_, _) => Refresh();
        choice.Unchecked += (_, _) => Refresh();
        choice.Click += (_, _) => PlayThemeSound("toggle");
        // Keep one native tab stop and extend its hit area through the card padding.
        card.Tapped += (_, args) =>
        {
            if (!ReferenceEquals(args.OriginalSource, card) || !choice.IsEnabled)
                return;
            args.Handled = true;
            choice.Focus(FocusState.Pointer);
            choice.IsChecked = choice.IsChecked != true;
            PlayThemeSound("toggle");
        };
        return card;
    }

    private Button WelcomeButton(string id, string key, bool primary)
    {
        var button = new Button
        {
            Content = _text.Get(key), MinHeight = 38, MinWidth = primary ? 112 : 76,
            Padding = new Thickness(15, 6, 15, 6),
            Template = (ControlTemplate)Root.Resources[primary ? "LaunchButtonTemplate" : "SolidSurfaceButtonTemplate"],
            Background = (Brush)Root.Resources[primary ? "AccentBrush" : "ControlRestBrush"],
            BorderBrush = (Brush)Root.Resources[primary ? "LaunchBorderBrush" : "ControlStrokeBrush"],
            Foreground = (Brush)Root.Resources[primary ? "AccentLabelBrush" : "TextBrush"],
            BorderThickness = new Thickness(1), FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
        };
        AutomationProperties.SetAutomationId(button, id);
        LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(ControlDesignCornerRadius));
        return button;
    }

    private Grid BuildWelcomeSurface(LauncherDialogTheme theme, Grid pages, Button skip, Button back, Button next)
    {
        // Keep onboarding wholly above the first-frame shield. Only this short-lived
        // surface paints the coast here. The actual home and its controls stay hidden.
        var surface = new Grid
        {
            Background = new SolidColorBrush(_shellPalette.Background),
            TabFocusNavigation = KeyboardNavigationMode.Cycle,
        };
        surface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        surface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var footer = new Grid { ColumnSpacing = 8 };
        GradientStop? edge = null, clear = null;
        if (_horizonEnabled)
        {
            var art = new RepositoryHorizon();
            art.PaintCity(_appearance.Theme, _palette.IsDark);
            var ground = _shellPalette.Background;
            edge = new GradientStop { Color = LauncherPalette.WithAlpha(ground, 219) };
            clear = new GradientStop { Color = LauncherPalette.WithAlpha(ground, 0) };
            var shade = new Border
            {
                IsHitTestVisible = false,
                Background = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0), EndPoint = new Point(1, 0),
                    GradientStops = { new GradientStop { Color = ground, Offset = .10 }, edge, clear }
                }
            };
            Grid.SetRowSpan(art, 2);
            Grid.SetRowSpan(shade, 2);
            surface.Children.Add(art);
            surface.Children.Add(shade);
            pages.HorizontalAlignment = footer.HorizontalAlignment = HorizontalAlignment.Left;
        }

        void Fit(double width, double height)
        {
            double inset = Math.Clamp(width * .05, 16, 68);
            bool spacious = edge is not null && width >= 840;
            double content = spacious ? Math.Clamp(width * .58, 590, 740) : Math.Min(740, Math.Max(0, width - 2 * inset));
            double column = content + inset * 2;
            pages.Width = footer.Width = column;
            pages.Padding = new Thickness(inset, height > 600 ? 34 : 16, inset, 4);
            footer.Padding = new Thickness(inset, 12, inset, height > 600 ? 26 : 14);
            if (edge is null || clear is null || width <= 0) return;
            // Maintain a quiet reading area even above the brightest part of the sky.
            edge.Offset = Math.Min(.98, (content + inset) / width);
            clear.Offset = Math.Min(1, edge.Offset + .17);
            if (!spacious) clear.Offset = 1;
        }
        Fit(WelcomeHost.ActualWidth, WelcomeHost.ActualHeight);
        surface.SizeChanged += (_, args) => Fit(args.NewSize.Width, args.NewSize.Height);
        surface.Children.Add(pages);

        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        skip.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(back, 1);
        Grid.SetColumn(next, 2);
        footer.Children.Add(skip);
        footer.Children.Add(back);
        footer.Children.Add(next);
        Grid.SetRow(footer, 1);
        surface.Children.Add(footer);
        return surface;
    }

    private async Task InstallWelcomeThemesAsync()
    {
        if (_closed || Root.XamlRoot is not { } root || _themePackStore is not { } store)
            return;

        var pending = WelcomeThemeDownloads.ToList();
        var applyId = WelcomeApplyThemeId;
        // An interrupted batch may leave installed packs behind before the first refresh.
        if (pending.Count > 0)
            PreserveKeySoundSource();
        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var client = new LauncherThemeCatalogClient(LauncherHttpAccess.Client);
        while (pending.Count > 0 && !_closed)
        {
            var errors = new List<LauncherThemeCatalogEntry>();
            var status = LauncherDialog.Text(_text.Get("themeStoreLoading"), theme);
            var bar = new ProgressBar { Minimum = 0, Maximum = 100 };
            var detail = LauncherDialog.Text("", theme with { Text = theme.Muted });
            var body = new StackPanel { Spacing = 12, Children = { status, bar, detail } };
            var dialog = LauncherDialog.Create(root, theme, _text.Get("welcomeTheme"), body,
                closeButtonText: _text.Get("cancel"), defaultButton: ContentDialogButton.Close);
            AutomationProperties.SetAutomationId(dialog, "WelcomeThemeDownload");
            AttachDialogBackSound(dialog);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            bool completed = false;
            async Task DownloadAsync()
            {
                long total = pending.Sum(entry => entry.SizeBytes);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                void Update(long bytes)
                {
                    if (completed || _closed || cancel.IsCancellationRequested) return;
                    bar.Value = Math.Clamp(100d * bytes / total, 0, 100);
                    detail.Text = string.Format(_text.Get("welcomeThemeBytes"), bytes / 1e6, total / 1e6,
                        bytes / 1e6 / Math.Max(.1, clock.Elapsed.TotalSeconds));
                }
                Update(0);
                var progress = new WelcomeThemeDownloadProgress(new Progress<long>(Update));
                for (int i = 0; i < pending.Count; i++)
                {
                    if (_closed || cancel.IsCancellationRequested) return;
                    var entry = pending[i];
                    progress.BeginItem();
                    status.Text = string.Format(_text.Get("welcomeThemeProgress"), i + 1, pending.Count, entry.DisplayName);
                    try
                    {
                        await LauncherThemeDefaults.InstallWelcomeThemeAsync(client, store, entry,
                            Path.Combine(LauncherPaths.CacheDir, "theme-packs"), progress, cancel.Token);
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
                    catch (Exception error) when (IsThemeStoreError(error) || error is InvalidDataException or
                        InvalidOperationException or LauncherThemeCatalogException or LauncherThemeDownloadException)
                    {
                        errors.Add(entry);
                        LauncherLog.Write("themes", $"Welcome theme {entry.Id} failed ({error.GetType().Name}).");
                    }
                }
                if (_closed || cancel.IsCancellationRequested) return;
                completed = true;
                dialog.Hide();
            }

            Task download = Task.CompletedTask;
            dialog.Opened += (_, _) => download = DownloadAsync();
            dialog.Closing += (_, _) => cancel.Cancel();
            await LauncherDialog.TryShowSerializedAsync(dialog, "themes");
            cancel.Cancel();
            await download;
            if (_closed) return;
            if (!await UpdateThemeInventoryAsync(BeginThemeScan())) return;
            if (!completed) return;
            if (errors.Count == 0) break;

            var failedNames = string.Join(", ", errors.Select(entry => entry.DisplayName));
            var retry = LauncherDialog.Create(root, theme, _text.Get("welcomeTheme"),
                LauncherDialog.Text(string.Format(_text.Get("welcomeThemeFailed"), failedNames), theme),
                primaryButtonText: _text.Get("themeStoreRetry"), closeButtonText: _text.Get("close"));
            AttachDialogBackSound(retry);
            if (await LauncherDialog.TryShowSerializedAsync(retry, "themes") != ContentDialogResult.Primary)
                break;
            pending = errors;
        }

        // A download-only selection never changes the active pack or key sounds.
        if (!_closed && applyId is not null && _installedThemePacks.Any(pack => pack.Id == applyId))
            PreferencesPane.ApplyWelcomeTheme(applyId, WelcomeUseThemeSounds);
    }
}
