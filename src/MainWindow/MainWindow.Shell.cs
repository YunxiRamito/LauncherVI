using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;

namespace LauncherVI;

internal enum ShellPage { Home, Launch, Workshop, Settings }

public sealed partial class MainWindow
{
    private ShellPage _basePage, _visiblePage;
    private bool OnLaunchPage => _basePage == ShellPage.Launch;
    private int _navigationGeneration;
    private Storyboard? _navMotion, _pageMotion;
    private Button[] _links = [];
    private bool ShellMotion => AnimateHome && !_highContrast && !_startupHomePending
        && !_hiddenInTray && !_themeSurfaceSuspended && Root.IsLoaded;

    private void InitializeShell()
    {
        _links = [NavHome, NavLaunch, NavWorkshop, NavSettings];
        for (int i = 0; i < _links.Length; i++)
        {
            var button = _links[i];
            button.KeyboardAccelerators.Add(new KeyboardAccelerator
            {
                Key = (VirtualKey)((int)VirtualKey.Number1 + i),
                Modifiers = VirtualKeyModifiers.Control
            });
            button.SizeChanged += (_, _) => PositionPageMark(false);
        }
        ShellNav.SizeChanged += (_, _) => { PositionPageMark(false); UpdateTitleHitRegions(); };
        Root.SizeChanged += (_, args) => ResizeShellBar(args.NewSize.Width);
        PreferencesPane.SectionChanged += page => SelectPageMark(page);
        PreferencesPane.Dismissed += (_, _) => SelectPageMark(_basePage);
        RepositoryPickerPanel.CatalogChanged += InvalidateShelf;
        RepositoryPickerPanel.BeforeShow += () =>
        {
            if (!_pickerPalettePending || _closed) return;
            ApplyRepositoryPickerPalette(_shellPalette, _highContrast);
        };
        InitializeFramePreview();
        Root.PreviewKeyDown += ShellNavigationKeyDown;
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) HideFramePreview();
        };
        Closed += (_, _) =>
        {
            ++_navigationGeneration;
            HideFramePreview();
            FinishPageMotion();
            FinishHorizonTransition();
            if (_navMotion is { } moving) StopHomeStoryboard(moving);
        };
    }

    private void ShellNavigationKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || args.KeyStatus.IsMenuKeyDown || _closed || _startupHomePending ||
            _launchLoadingScreenOpen || _themePlaybackHidesCaption || _customRepositoryDialogOpen ||
            Root.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not Button source) return;
        var key = args.Key switch
        {
            VirtualKey.GamepadDPadLeft => VirtualKey.Left,
            VirtualKey.GamepadDPadRight => VirtualKey.Right,
            VirtualKey.GamepadDPadUp => VirtualKey.Up,
            VirtualKey.GamepadDPadDown => VirtualKey.Down,
            _ => args.Key
        };
        if (key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)) return;
        if (ShellNeighbor(source, key) is not { } next) return;
        if (next.Focus(FocusState.Keyboard))
        {
            args.Handled = true;
            PlayThemeSound("select");
        }
    }

    private Control? ShellNeighbor(Button source, VirtualKey key)
    {
        int index = Array.IndexOf(_links, source);
        if (index >= 0)
        {
            if (key == VirtualKey.Left && index > 0) return _links[index - 1];
            if (key == VirtualKey.Right && index < _links.Length - 1) return _links[index + 1];
            if (key != VirtualKey.Down) return null;
            if (PreferencesPane.IsOpenAndActive) return PreferencesPane.SectionFocusTarget;
            if (MainOverlayOpen) return null;
            if (OnLaunchPage) return CurrentShelfButton() ?? ShelfBrowse;
            return LaunchButton.IsEnabled ? LaunchButton : RepositoryPicker.FocusTargetButton;
        }
        if (!OnLaunchPage || MainInteractionBlocked) return null;
        if (source == ShelfBrowse)
            return key switch
            {
                VirtualKey.Up => NavLaunch,
                VirtualKey.Right => HomeGraphics,
                VirtualKey.Down => CurrentShelfButton(),
                _ => null
            };

        // The lists are rebuilt as the selected version changes. Resolve each
        // neighbor from the current children, without retaining recycled items.
        if (source.Parent == ShelfItems)
        {
            int i = ShelfItems.Children.IndexOf(source);
            return key switch
            {
                VirtualKey.Up => i > 0 ? ShelfItems.Children[i - 1] as Control : ShelfBrowse,
                VirtualKey.Down when i >= 0 && i + 1 < ShelfItems.Children.Count => ShelfItems.Children[i + 1] as Control,
                VirtualKey.Right => FirstBuildButton() ?? RepositoryPicker.FocusTargetButton,
                _ => null
            };
        }
        if (source.Parent != BuildChoices) return null;
        int slot = BuildChoices.Children.IndexOf(source);
        return key switch
        {
            VirtualKey.Left => slot > 0 ? BuildChoices.Children[slot - 1] as Control : CurrentShelfButton(),
            VirtualKey.Right when slot >= 0 && slot + 1 < BuildChoices.Children.Count => BuildChoices.Children[slot + 1] as Control,
            VirtualKey.Down => RepositoryPicker.FocusTargetButton,
            VirtualKey.Up => HomeGraphics,
            _ => null
        };
    }

    private void LocalizeShell()
    {
        string[] titles = ["shellHome", "shellLaunch", "workshopSection", "settings"];
        for (int i = 0; i < _links.Length; i++)
        {
            string label = _text.Get(titles[i]);
            _links[i].Content = label;
            AutomationProperties.SetName(_links[i], label);
            ToolTipService.SetToolTip(_links[i], $"{label}  Ctrl+{i + 1}");
        }
        ShelfTitle.Text = _text.Get("shellProjects");
        BuildsTitle.Text = _text.Get("shellVersions");
        var browse = _text.Get("shellBrowse");
        AutomationProperties.SetName(ShelfBrowse, browse);
        ToolTipService.SetToolTip(ShelfBrowse, browse);
        SelectPageMark(_visiblePage);
        InvalidateShelf();
        ResizeShellBar(Root.ActualWidth);
    }

    private void ResizeShellBar(double width)
    {
        if (width <= 0) return;
        HideFramePreview();
        bool compact = width < 870;
        VersionBadge.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        TitleBrand.Visibility = width < 665 ? Visibility.Collapsed : Visibility.Visible;
        TitleBarContent.Margin = new Thickness(compact ? 9 : 26, 0, 0, 0);
        ShellBrand.FontSize = compact ? 16 : 21;
        ShellLinks.Spacing = compact ? 0 : 4;
        foreach (var link in _links)
        {
            link.FontSize = width < 710 ? 13 : compact ? 14 : 16;
            link.Padding = new Thickness(width < 710 ? 6 : compact ? 9 : 16, 0, width < 710 ? 6 : compact ? 9 : 16, 0);
            link.MinWidth = compact ? 38 : 46;
        }
        UpdateTitleHitRegions();
    }

    private void SelectPageMark(ShellPage page)
    {
        bool move = page != _visiblePage;
        _visiblePage = page;
        HideFramePreview();
        for (int i = 0; i < _links.Length; i++)
        {
            var link = _links[i];
            bool selected = (ShellPage)i == page;
            link.Foreground = (Brush)Root.Resources[selected ? "GreetingAccentBrush" : "TextBrush"];
            link.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            AutomationProperties.SetItemStatus(link, selected ? _text.Get("shellActive") : string.Empty);
        }
        PositionPageMark(move);
    }

    private void PositionPageMark(bool animate)
    {
        if (_links.Length == 0 || _closed || ShellNav.ActualWidth <= 0) return;
        var button = _links[(int)_visiblePage];
        if (!button.IsLoaded || button.ActualWidth <= 0) return;
        double x = button.TransformToVisual(ShellNav).TransformPoint(new(0, 0)).X +
            (button.ActualWidth - NavMark.Width) / 2;
        double previous = NavMotion.X;
        if (_navMotion is { } motion) StopHomeStoryboard(motion);
        NavMotion.X = x;
        if (!animate || !ShellMotion || Math.Abs(x - previous) < 1) return;
        _navMotion = new Storyboard { FillBehavior = FillBehavior.Stop };
        ShellTween(_navMotion, NavMotion, "X", previous, x, 250);
        _navMotion.Begin();
    }

    private async void ShellLink_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button target) return;
        int index = Array.IndexOf(_links, target);
        if (index >= 0) await NavigateToAsync((ShellPage)index);
    }

    private async Task NavigateToAsync(ShellPage page)
    {
        if (_closed || _startupHomePending || _themePlaybackHidesCaption || _launchLoadingScreenOpen
            || _customRepositoryDialogOpen || PreferencesPane.HasOpenTransientPopup) return;
        int ticket = ++_navigationGeneration;
        HideFramePreview();
        if (RepositoryPicker.IsOpen) RepositoryPickerPanel.Dismiss();
        if (ConsolePane.IsOpen) ConsolePane.Dismiss();
        if (AiChatDrawer.IsOpen) AiChatDrawer.Dismiss();
        if (ParamsFlyout.IsOpen) ParamsFlyout.Dismiss();
        // Opening a section also cancels any previous in-flight dismissal.
        if (page is ShellPage.Workshop or ShellPage.Settings)
        {
            if (PreferencesPane.IsOpenAndActive && page == _visiblePage) return;
            SetMainInteractive(false);
            SetSettingsRailVisible(false, animate: false);
            PreferencesPane.Open(_links[(int)page], !ShellMotion, _text.Get,
                page == ShellPage.Workshop ? "workshopSection" : "general");
            return;
        }
        // Prepare the destination under the outgoing surface before it fades.
        // Otherwise the last base page shows through and its tab briefly lights up.
        bool dismissing = PreferencesPane.IsOpen;
        bool changed = _basePage != page;
        _basePage = page;
        SelectPageMark(page);
        if (changed)
        {
            FinishPageMotion();
            SetShellBrushes();
            HomeWidgets.Visibility = OnLaunchPage ? Visibility.Collapsed : Visibility.Visible;
            LaunchShelf.Visibility = OnLaunchPage ? Visibility.Visible : Visibility.Collapsed;
            HomeProfile.Visibility = OnLaunchPage ? Visibility.Collapsed : Visibility.Visible;
            UpdateLayoutWidth(ScaledContent.Width);
            RenderRepositorySelection();
            ApplyOverlayVisibility();
            _spatialCentersValid = false;
            UpdateFocusTargets();
            if (!dismissing && ShellMotion) AnimatePage();
        }
        if (dismissing && !await PreferencesPane.DismissAsync()) return;
        if (ticket != _navigationGeneration || _closed || _themePlaybackHidesCaption || _launchLoadingScreenOpen) return;
        RefreshMainInteractive();
        _links[(int)page].Focus(FocusState.Programmatic);
    }

    private static void ShellTween(Storyboard story, DependencyObject target, string property,
        double from, double to, int ms)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        story.Children.Add(animation);
    }

    private void AnimatePage()
    {
        var story = new Storyboard { FillBehavior = FillBehavior.Stop };
        var target = OnLaunchPage ? LaunchShelf : HomeWidgets;
        target.RenderTransform = new TranslateTransform();
        ShellTween(story, target.RenderTransform, "X", OnLaunchPage ? -30 : 18, 0, 280);
        ShellTween(story, target, "Opacity", 0, 1, 195);
        ShellTween(story, BottomDock, "Opacity", .18, 1, 230);
        ShellTween(story, RepositoryOffset, "X", OnLaunchPage ? 30 : -24, 0, 310);
        story.Completed += (_, _) =>
        {
            if (ReferenceEquals(_pageMotion, story)) FinishPageMotion();
        };
        _pageMotion = story;
        story.Begin();
    }

    private void FinishPageMotion()
    {
        if (_pageMotion is not { } motion) return;
        _pageMotion = null;
        StopHomeStoryboard(motion);
    }
}
