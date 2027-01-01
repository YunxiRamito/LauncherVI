using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;


namespace LauncherVI;

public sealed partial class MainWindow
{
    private enum MultiplayerView { Choice, Official, Explore }

    private MultiplayerView _mpView;
    private MultiplayerPoster? _mpPoster;
    private PosterFrame _mpFrame, _mpFrom, _mpTo;
    private long _mpBegan;
    private int _mpDuration;
    private PosterFrame _mpHoverFrom;
    private float _mpHoverBeganMs, _mpHoverDurationMs;
    private bool ReturningToChoice => _mpAnimating && _mpFrom.Direction != 0 && _mpTo.Direction == 0;
    private Button? _mpHover;
    private ReturnHint _mpHintTarget;
    private Storyboard? _mpHintFade;
    private bool _mpAnimating, _mpFocusPending;
    private int _mpViewGeneration;
    private MultiplayerView _mpReturnTo;

    private static void DescribeMp(FrameworkElement target, string name)
    {
        AutomationProperties.SetName(target, name);
        ToolTipService.SetToolTip(target, name);
    }

    private SkinLayoutScope? _mpTitle;
    private bool PosterTitle => MpVisible && !_highContrast;

    // Limit the light title ink to the poster. Restore each original palette
    // brush on exit, including any custom theme applied to the other pages.
    private void SyncPosterTitle()
    {
        if (PosterTitle == (_mpTitle is not null)) return;
        _mpTitle?.Dispose();
        _mpTitle = null;
        if (PosterTitle)
        {
            var scope = _mpTitle = new SkinLayoutScope();
            var text = (Brush)MultiplayerPane.Resources["MpCaptionText"];
            var accent = (Brush)MultiplayerPane.Resources["MpCaptionAccent"];
            var muted = (Brush)MultiplayerPane.Resources["MpCaptionMuted"];
            scope.Set(ShellBrand, TextBlock.ForegroundProperty, text);
            scope.Set(ShellBrand.Inlines[^1], Microsoft.UI.Xaml.Documents.TextElement.ForegroundProperty, accent);
            scope.Set(VersionBadgeText, TextBlock.ForegroundProperty, muted);
            scope.Set(AiTitleButton, Control.ForegroundProperty, accent);
            scope.Set(ConsoleButton, Control.ForegroundProperty, text);
            foreach (var mark in new[] { MinimizeMark, MaximizeMark, CloseMark })
                scope.Set(mark, IconElement.ForegroundProperty, text);
            if (!DetachedNavigation)
            {
                scope.Set(NavMark, Border.BackgroundProperty, accent);
                foreach (var link in _links)
                    scope.Set(link, Control.ForegroundProperty, link == NavMultiplayer ? accent : text);
            }
        }
        SetCaptionColors();
        UpdateAiEntrySweep();
    }

    private void ConfigureMultiplayerPresentation()
    {
        SyncPosterTitle();
        MultiplayerPane.RequestedTheme = _highContrast ? ElementTheme.Default : ElementTheme.Dark;
        MultiplayerPane.Background = _highContrast ? (Brush)Root.Resources["SurfaceBrush"] : null;
        MultiplayerTitle.Foreground = _highContrast ? (Brush)Root.Resources["TextBrush"]
            : (Brush)MultiplayerPane.Resources["MpWordmark"];
        if (_highContrast)
        {
            ClearMultiplayerPreview(immediate: true);
            ClearOfficialMedia();
            ReleasePoster();
        }
        else if (_mpPoster is null)
        {
            // A theme change or closing an overlay can restore this page
            // without running the normal navigation storyboard.
            if (MountPoster() is { } poster)
                _ = _modules.Theme.RunAsync("multiplayer.poster.reveal", () => RevealLatePosterAsync(poster));
            else MultiplayerPane.Background = MpArtHost.Background;
        }
        foreach (var button in new[] { MultiplayerJoin, MpConnect })
        {
            button.Template = LaunchButton.Template;
            button.Foreground = LaunchButton.Foreground;
            button.Background = LaunchButton.Background;
            button.BorderBrush = LaunchButton.BorderBrush;
            button.BorderThickness = LaunchButton.BorderThickness;
            button.CornerRadius = new CornerRadius(EffectiveWindowStyle == AppearanceWindowStyle.Windows11 ? 8 : 2);
        }
        MpOfficialText.Text = MpText("official");
        MpExploreText.Text = MpDirectoryTitle.Text = MpText("explore");
        MpBack.Foreground = _highContrast ? (Brush)Root.Resources["TextBrush"] : MpOfficial.Foreground;
        MpBackShade.Visibility = _highContrast ? Visibility.Collapsed : Visibility.Visible;
        ShowReturnHint(MpBack.IsPointerOver);
        MpSearch.PlaceholderText = MpText("search");
        MpAddress.PlaceholderText = MpText("addressHint");
        MpConnect.Content = MpText("connect");
        MpClear.Content = MpText("reset");
        MpServerHeading.Text = MpText("rows");
        MpRepoHeading.Text = MpText("folder");
        MpStatusHeading.Text = MpText("population");
        MpManualHeading.Text = MpText("manual");
        MpOfficialFilmNote.Text = MpText("trailerTesting");
        AutomationProperties.SetName(MpOfficialFilm, MpText("trailerTesting"));
        AutomationProperties.SetName(MpOfficial, MpOfficialText.Text);
        AutomationProperties.SetName(MpExplore, MpExploreText.Text);
        AutomationProperties.SetName(MpSearch, MpSearch.PlaceholderText);
        AutomationProperties.SetName(MpAddress, MpText("address"));
        AutomationProperties.SetName(MpConnect, MpText("connect"));
        if (!PosterMotionEnabled && _mpPreviewServer is { } selected &&
            (_mpLoadingTrailer || !_mpPreviewPending && _mpPreview?.HasVideo == true))
            PreviewServer(selected, posterOnly: true);
        if (!PosterMotionEnabled)
        {
            _mpPoster?.FinishBackgroundFade();
            _mpOfficialPlayer?.SetPlayerVisible(MpMediaVisible, reduceMotion: true);
        }
        UpdatePreviewControls();
        DescribeMp(MpBack, _text.Get("back") + "  Esc");
        DescribeMp(MpRefresh, MpText("refresh"));
        DescribeMp(MpRemove, MpText("remove"));
        SizeMultiplayer();
        if (!_mpAnimating || !PosterMotionEnabled) PresentMultiplayer(immediate: true);
    }

    private MultiplayerPoster? MountPoster()
    {
        if (_mpPoster is not null) return _mpPoster;
        // A failed Win2D host must not interrupt navigation or joining a server.
        if (!_modules.Theme.TryRun("multiplayer.poster.mount", () =>
        {
            _mpPoster = new MultiplayerPoster(_modules.Theme);
            MpArtHost.OpacityTransition = null;
            MpArtHost.Opacity = 0;
            MpArtHost.Children.Add(_mpPoster.Surface);
            MpArtHost.Visibility = Visibility.Visible;
            TitleBarContainer.SizeChanged += MultiplayerTitle_SizeChanged;
            UpdatePosterInsets();
        })) _modules.Theme.Cleanup("multiplayer.poster.unmount", ReleasePoster);
        return _mpPoster;
    }

    private async Task RevealLatePosterAsync(MultiplayerPoster poster)
    {
        await poster.FirstPaint;
        if (!MpVisible || _mpPoster != poster || _highContrast) return;
        MpArtHost.OpacityTransition = PosterMotionEnabled ? new ScalarTransition
        {
            Duration = TimeSpan.FromMilliseconds(PagePreset == SkinMotionPreset.Native
                ? 167 : SkinMotionPolicy.Spec(PagePreset).EnterMs)
        } : null;
        MpArtHost.Opacity = 1;
    }

    private void MultiplayerTitle_SizeChanged(object sender, SizeChangedEventArgs args) => UpdatePosterInsets();

    private void UpdatePosterInsets()
    {
        if (_mpPoster is null) return;
        MpArtHost.Margin = new Thickness(SideNavigationActive ? SideNavigationHost.ActualWidth : 0, 0, 0,
            BottomNavigationActive ? BottomNavigationHost.ActualHeight : 0);
        MpPreviewLayer.Margin = MpArtHost.Margin;
        MpBackShade.Margin = MpArtHost.Margin;
        MpPreviewTop.Height = TitleBarContainer.ActualHeight * 1.94;
        _mpPoster.SetTitleHeight((float)TitleBarContainer.ActualHeight);
    }

    private void ReleasePoster()
    {
        if (_mpPoster is not { } poster) return;
        _mpPoster = null;
        poster.Dispose();
        _modules.Theme.Cleanup("multiplayer.poster.title", () => TitleBarContainer.SizeChanged -= MultiplayerTitle_SizeChanged);
        MpArtHost.Visibility = Visibility.Collapsed;
        MpArtHost.OpacityTransition = null;
        MpArtHost.Opacity = 0;
        MpArtHost.Children.Clear();
    }

    private void StopMultiplayerPresentation()
    {
        ++_mpViewGeneration;
        _modules.Theme.Cleanup("multiplayer.poster.stop", StopPosterAnimation);
        _modules.Theme.Cleanup("multiplayer.official.stop", () => ClearOfficialMedia());
        _modules.Theme.Cleanup("multiplayer.preview.stop", () => ClearMultiplayerPreview(immediate: true));
        _modules.Theme.Cleanup("multiplayer.poster.release", ReleasePoster);
        MpBackShade.Visibility = Visibility.Collapsed;
        _mpView = MultiplayerView.Choice;
        ShowReturnHint(false);
        _mpHover = null;
        _mpFrame = _mpFrom = _mpTo = default;
        _mpFocusPending = false;
        _mpActiveKey = null;
        _mpRowSource = null;
        MpRows.Children.Clear();
        MpAddress.Text = MpSearch.Text = "";
        MpProblem.Visibility = Visibility.Collapsed;
        ApplyMultiplayerFrame();
    }

    private void SizeMultiplayer()
    {
        double w = MultiplayerPane.ActualWidth, h = MultiplayerPane.ActualHeight;
        if (w < 1 || h < 1) return;
        UpdatePosterInsets();
        double s = Math.Clamp(Math.Min(w / 1672, h / 879), .48, 1.32);
        bool small = w < 840 || h < 430;
        bool shortView = h < 365;
        double body = Math.Clamp(21 * s, 13, 22);
        double edge = Math.Max(12, w * .036);
        double field = Math.Max(32, 62 * s);
        double row = Math.Max(32, 48 * s);

        foreach (var fit in new[] { MpOfficialFit, MpExploreFit })
        {
            fit.Height = Math.Min(w * .109, Math.Clamp(56 * s, 27, 83));
            fit.Margin = new Thickness(10, 0, 10, Math.Max(9, 25 * s));
        }
        SizeReturnStrip(MpBack.HorizontalAlignment == HorizontalAlignment.Left);
        // Centre just to the left of the expanded VI. Leave the return strip and
        // the bottom account controls outside the player's bounds at every scale.
        double filmWidth = Math.Min(w * .33, h * .80);
        MpOfficialFilm.Width = filmWidth;
        MpOfficialFilm.Height = filmWidth * 9 / 16;
        double inkRight = PosterFrame.Dusk.Mark * w + 203 * PosterFrame.Unit((float)w, (float)h) * PosterFrame.Dusk.LetterScale;
        double filmLeft = Math.Max(.712 * w - filmWidth / 2, inkRight + 4 - filmWidth);
        MpOfficialFilm.Margin = new Thickness(filmLeft, .475 * h - MpOfficialFilm.Height / 2, 0, 0);
        MpOfficialFilmNote.FontSize = Math.Clamp(15 * s, 12, 16);
        MultiplayerBody.Width = Math.Min(w * .267, Math.Max(180, 409 * s));
        MultiplayerBody.Margin = new Thickness(edge, 0, 0, Math.Max(10, 37 * s));
        MpTitleFit.MaxWidth = MultiplayerBody.Width;
        MpTitleFit.Height = Math.Clamp(Math.Min(96 * s, h * .12), 30, 117);
        if (shortView) MultiplayerBody.Margin = new Thickness(edge, 0, 0, 10);
        MpRepository.FontSize = body;
        MultiplayerPicker.Height = row;
        MultiplayerJoin.Height = Math.Max(36, 73 * s);
        MultiplayerStatus.Width = Math.Max(33, 58 * s);
        MpStartIcon.FontSize = Math.Max(14, 22 * s);
        MultiplayerAction.FontSize = Math.Max(16, 26 * s);
        MpAccountName.FontSize = Math.Max(15, 24 * s);
        MultiplayerServerName.FontSize = Math.Max(13, 19 * s);
        MultiplayerDetails.Margin = new Thickness(0, 0, Math.Max(8, 15 * s), Math.Max(11, 31 * s));
        MultiplayerDetails.Width = Math.Max(115, w * .207);
        MpAvatar.Visibility = w < 760 ? Visibility.Collapsed : Visibility.Visible;
        MpAvatar.Width = MpAvatar.Height = Math.Max(31, 62 * s);
        MultiplayerHint.FontSize = Math.Max(12, 17 * s);
        MultiplayerHint.Margin = new Thickness(0, 1, 0, 0);

        double start = w < 840 ? w * .385 : w * .465;
        MpPreviewTools.Margin = new Thickness(edge, 0, 0, Math.Max(9, 23 * s));
        SizePreviewName();
        MpPreviewName.FontSize = body;
        MpPreviewWash.StartPoint = new(w < 840 ? .19 : .26, 0);
        MpPreviewWash.EndPoint = new(w < 840 ? .455 : .535, 0);
        MpDirectory.Margin = new Thickness(start, shortView ? 9 : Math.Max(14, 54 * s),
            w * (small ? .025 : .045), shortView ? 9 : Math.Max(16, 63 * s));
        MpDirectoryTitleFit.Height = Math.Max(26, 65 * s);
        MpDirectoryTitleFit.Margin = new Thickness(0, 0, 0, shortView ? 4 : 26 * s);
        MpSearch.Height = MpRefresh.Height = MpAddress.Height = MpConnect.Height = field;
        MpRefresh.Width = Math.Max(35, 68 * s);
        MpConnect.Width = Math.Max(68, 160 * s);
        MpSearch.FontSize = MpAddress.FontSize = body;
        double pad = Math.Max(3, Math.Floor((field - body * 1.4) / 2) - 1);
        MpSearch.Padding = new Thickness(35, pad, 7, 1);
        MpAddress.Padding = new Thickness(12, pad, 7, 1);
        MpConnect.FontSize = Math.Max(14, 23 * s);
        MpManualHeading.FontSize = Math.Max(16, 28 * s);
        MpManualHeading.Margin = new Thickness(0, shortView ? 2 : 21 * s, 0, shortView ? 2 : 12 * s);
        MpProblem.FontSize = Math.Max(12, 17 * s);
        MpHeadings.Height = Math.Max(25, 57 * s);
        MpHeadings.Margin = new Thickness(0, shortView ? 2 : 20 * s, 0, 0);
        MpHeadings.ColumnDefinitions[3].Width = new GridLength(Math.Max(53, 88 * s));
        MpHeadings.ColumnDefinitions[1].Width = w < 750 ? new GridLength(0) : new GridLength(1.1, GridUnitType.Star);
        MpRepoHeading.Visibility = w < 750 ? Visibility.Collapsed : Visibility.Visible;
        MpServerHeading.FontSize = MpRepoHeading.FontSize = MpStatusHeading.FontSize = Math.Max(12, 19 * s);
        MpManualHeading.Visibility = shortView ? Visibility.Collapsed : Visibility.Visible;
        MpRowsScroll.Margin = new Thickness(0, 0, 0, shortView ? 6 : 0);
        MpActive.Margin = shortView ? new Thickness(0, 2, 0, 5) : new Thickness(0, 6, 0, 1);
        MpDirectoryTitleFit.Visibility = h < 294 ? Visibility.Collapsed : Visibility.Visible;
        MpEmptyText.FontSize = body;
        MpActiveRepo.MaxWidth = w * .35;
        MpContinue.MaxWidth = w * .245;
        foreach (Grid item in MpRows.Children) SizeMultiplayerRow(item);
    }

    private void SizeReturnStrip(bool left)
    {
        double w = MultiplayerPane.ActualWidth, h = MultiplayerPane.ActualHeight;
        if (w < 1 || h < 1) return;
        // The full-height shade is outside ScaledContent. Match the button in viewport coordinates.
        MpBack.Width = PosterFrame.ReturnWidth(w);
        MpBackShade.Width = MpBack.Width * ContentViewport.ActualWidth / w;
        MpBackShade.HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        MpBackTint.StartPoint = new(left ? 1 : 0, 0);
        MpBackTint.EndPoint = new(left ? 0 : 1, 0);
        MpBackMark.Height = Math.Clamp(.155 * h, 35, Math.Clamp(.117 * w, 35, 144)) * (2d / 3);
        MpBackMark.Width = MpBackMark.Height * 64 / 104;
    }

    private void MpChoice_Entered(object sender, PointerRoutedEventArgs args)
    {
        if (_mpView != MultiplayerView.Choice || !MpVisible) return;
        _mpHover = (Button)sender;
        PresentMultiplayer();
    }

    private void MpChoice_Exited(object sender, PointerRoutedEventArgs args)
    {
        if (!ReferenceEquals(_mpHover, sender)) return;
        _mpHover = null;
        if (_mpView == MultiplayerView.Choice && MpVisible) PresentMultiplayer();
    }

    private void MpChoice_Focus(object sender, RoutedEventArgs args)
    {
        // Restoring focus during the reveal must not turn a return into a new hover.
        if (MpVisible && _mpView == MultiplayerView.Choice && !ReturningToChoice) PresentMultiplayer();
    }

    private void MpChoose_Click(object sender, RoutedEventArgs args) =>
        OpenMultiplayerView(ReferenceEquals(sender, MpOfficial) ? MultiplayerView.Official : MultiplayerView.Explore);

    private void OpenMultiplayerView(MultiplayerView view)
    {
        if (!MpVisible || MainInteractionBlocked || view == _mpView) return;
        if (_multiplayer.Working)
        {
            if (view == MultiplayerView.Choice) MpError("busy");
            return;
        }
        PlayThemeSound("select");
        if (_mpView != MultiplayerView.Choice) _mpReturnTo = _mpView;
        _mpHover = null;
        if (view != MultiplayerView.Explore && _mpPreviewServer is not null) ClearMultiplayerPreview();
        if (_mpView == MultiplayerView.Official) ClearOfficialMedia(returning: true);
        // A quick re-entry can reverse the closing clip before the old background was dropped.
        if (view == MultiplayerView.Official && _mpFrame.Official > 0) _mpPoster?.DropOfficialBackground();
        _mpView = view;
        ++_mpViewGeneration;
        _mpFocusPending = true;
        if (view == MultiplayerView.Choice)
        {
            ShowReturnHint(false);
            MpAddress.Text = "";
            MpProblem.Visibility = Visibility.Collapsed;
        }
        _multiplayer.SelectView(view == MultiplayerView.Official);
        PaintMultiplayer();
        PresentMultiplayer();
    }

    // Keep the whole strip clickable. Only its artwork responds to hover and focus.
    private void ShowReturnHint(bool over)
    {
        bool active = _mpView != MultiplayerView.Choice;
        var target = ReturnHint.For(active && over, active && MpBack.FocusState == FocusState.Keyboard, _highContrast);
        bool animate = PosterMotionEnabled && MpVisible && MpBack.IsLoaded &&
            MpBack.Visibility == Visibility.Visible && MpBackShade.Visibility == Visibility.Visible;
        if (animate && target == _mpHintTarget) return;

        // Snapshot the visible pose before interrupting the previous fade.
        double shade = MpBackShade.Opacity, arrow = MpBackMark.Opacity;
        _mpHintFade?.Stop();
        _mpHintFade = null;
        _mpHintTarget = target;
        MpBackShade.Opacity = target.Shade;
        MpBackMark.Opacity = target.Arrow;
        if (!animate || (shade == target.Shade && arrow == target.Arrow)) return;

        var spec = ReturnHint.Fade;
        int ms = target.Shade > shade || target.Arrow > arrow ? spec.EnterMs : spec.ExitMs;
        var fade = _mpHintFade = new Storyboard { FillBehavior = FillBehavior.Stop };
        SkinMotionEffects.Tween(fade, MpBackShade, "Opacity", shade, target.Shade, ms, spec);
        SkinMotionEffects.Tween(fade, MpBackMark, "Opacity", arrow, target.Arrow, ms, spec);
        fade.Begin();
    }

    private void MpBack_Entered(object sender, PointerRoutedEventArgs args) => ShowReturnHint(true);
    private void MpBack_Exited(object sender, PointerRoutedEventArgs args) => ShowReturnHint(false);
    private void MpBack_Focus(object sender, RoutedEventArgs args) => ShowReturnHint(MpBack.IsPointerOver);

    private void MpBack_Click(object sender, RoutedEventArgs args) => OpenMultiplayerView(MultiplayerView.Choice);

    private bool TryBackMultiplayer()
    {
        if (!MpVisible || _mpView == MultiplayerView.Choice || MainInteractionBlocked) return false;
        if (_mpView == MultiplayerView.Explore && MpSearch.FocusState != FocusState.Unfocused && MpSearch.Text.Length != 0)
            MpSearch.Text = "";
        else OpenMultiplayerView(MultiplayerView.Choice);
        return true;
    }

    private bool PosterMotionEnabled => ShellMotion && !_reduceMotion && !_highContrast && PagePreset != SkinMotionPreset.None;

    private void PresentMultiplayer(bool immediate = false)
    {
        var over = _mpHover ?? (MpOfficial.FocusState == FocusState.Keyboard ? MpOfficial :
            MpExplore.FocusState == FocusState.Keyboard ? MpExplore : null);
        PosterFrame target = _mpView switch
        {
            MultiplayerView.Official => PosterFrame.Dusk,
            MultiplayerView.Explore => PosterFrame.Bay,
            _ => new(0, 0, over == MpOfficial ? 1 : 0, over == MpExplore ? 1 : 0)
        };
        bool animate = !immediate && PosterMotionEnabled;
        if (animate && _mpAnimating && target == _mpTo) return;
        if (animate && ReturningToChoice && target.Direction == 0)
        {
            // The choice buttons reappear under the pointer partway through
            // the return. Blend just the hover, keeping the original travel clock.
            _mpHoverBeganMs = (float)Stopwatch.GetElapsedTime(_mpBegan).TotalMilliseconds;
            _mpHoverDurationMs = Math.Max(140, _mpDuration - _mpHoverBeganMs);
            _mpHoverFrom = _mpFrame;
            _mpTo = target;
            return;
        }
        _mpHoverDurationMs = 0;
        _mpFrom = _mpFrame;
        _mpTo = target;
        _mpDuration = animate ? _mpFrom.TravelTime(target) : 0;
        if (_mpDuration == 0)
        {
            StopPosterAnimation();
            _mpFrame = _mpTo;
            ApplyMultiplayerFrame();
            return;
        }
        _mpBegan = Stopwatch.GetTimestamp();
        if (!_mpAnimating)
        {
            _mpAnimating = true;
            CompositionTarget.Rendering += OnMultiplayerFrame;
        }
        ApplyMultiplayerFrame();
    }

    private void OnMultiplayerFrame(object? sender, object e)
    {
        if (!MpVisible) { StopPosterAnimation(); return; }
        float elapsed = PosterMotionEnabled ? (float)Stopwatch.GetElapsedTime(_mpBegan).TotalMilliseconds
            : float.PositiveInfinity;
        float t = elapsed / _mpDuration;
        _mpFrame = PosterFrame.Sample(_mpFrom, _mpTo, t);
        float hover = _mpHoverDurationMs > 0 ? (elapsed - _mpHoverBeganMs) / _mpHoverDurationMs : 1;
        if (hover < 1) _mpFrame = _mpFrame.WithHover(_mpHoverFrom, _mpTo, hover);
        if (t >= 1 && hover >= 1) StopPosterAnimation();
        ApplyMultiplayerFrame();
    }

    private void StopPosterAnimation()
    {
        if (_mpAnimating) CompositionTarget.Rendering -= OnMultiplayerFrame;
        _mpAnimating = false;
    }

    private void ApplyMultiplayerFrame()
    {
        var frame = _mpFrame;
        _mpPoster?.Present(frame);
        float amount = frame.Official + frame.Explore;
        void Layer(FrameworkElement panel, bool active, double opacity, double distance = 0)
        {
            panel.Opacity = Math.Clamp(opacity, 0, 1);
            panel.Visibility = active || panel.Opacity > .001 ? Visibility.Visible : Visibility.Collapsed;
            panel.IsHitTestVisible = active && panel.Opacity > .3;
            if (distance != 0) ((TranslateTransform)panel.RenderTransform).X = distance * (1 - panel.Opacity);
        }
        Layer(MpChoice, _mpView == MultiplayerView.Choice, 1 - PosterFrame.Ramp(0, .42f, amount));
        bool leftEdge = frame.Direction < 0;
        var side = leftEdge ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        if (MpBack.HorizontalAlignment != side)
        {
            MpBack.HorizontalAlignment = side;
            MpBackDirection.ScaleX = leftEdge ? -1 : 1;
            SizeReturnStrip(leftEdge);
            _spatialCentersValid = false;
        }
        Layer(MpBack, _mpView != MultiplayerView.Choice, frame.ArrowOpacity);
        Layer(MpLaunch, _mpView == MultiplayerView.Official, PosterFrame.Ramp(.46f, .92f, frame.Official), -19);
        if (_mpOfficialPlayer is not null && frame.Official >= .98f && _mpView == MultiplayerView.Official)
            RevealOfficialPlayer();
        Layer(MpDirectory, _mpView == MultiplayerView.Explore, PosterFrame.Ramp(.46f, .92f, frame.Explore), 22);

        if (MpChoice.Visibility == Visibility.Visible)
        {
            Feedback(MpOfficialLabel, MpOfficialRing, MpOfficialArrow, frame.Left);
            Feedback(MpExploreLabel, MpExploreRing, MpExploreArrow, frame.Right);
        }
        if (!_mpFocusPending || !MpVisible || MainInteractionBlocked) return;
        Control focus = _mpView switch
        {
            MultiplayerView.Choice => _mpReturnTo == MultiplayerView.Explore ? MpExplore : MpOfficial,
            MultiplayerView.Official => MultiplayerPicker,
            _ => MpSearch
        };
        if ((_mpView == MultiplayerView.Choice ? MpChoice : _mpView == MultiplayerView.Official ? MpLaunch : MpDirectory).Opacity < .65) return;
        _mpFocusPending = false;
        _spatialCentersValid = false;
        var generation = _mpViewGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (MpVisible && _mpViewGeneration == generation && !MainInteractionBlocked && focus.IsEnabled && focus.IsLoaded)
                focus.Focus(FocusState.Programmatic);
        });

        void Feedback(StackPanel label, Border ring, FontIcon arrow, float hover)
        {
            ((TranslateTransform)label.RenderTransform).Y = -3 * hover;
            ((TranslateTransform)ring.RenderTransform).X = 7 * hover;
            bool active = !_highContrast && hover > .5;
            if ((ring.Background is not null) == active) return;
            ring.Background = active ? ring.BorderBrush : null;
            arrow.Foreground = active ? MpArtHost.Background : ring.BorderBrush;
        }
    }
}
