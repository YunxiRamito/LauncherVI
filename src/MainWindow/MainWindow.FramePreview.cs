using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherWidgetSettings _frameSettings = new();
    private string _localGpu = "";
    private DispatcherQueueTimer? _frameDelay;
    private Control? _frameAnchor;
    private bool _frameClosing, _readingPreview;

    private async Task CacheFrameGpuAsync()
    {
        string local = await Task.Run(PortWatchParser.DetectLocalGpu);
        if (_closed) return;
        _localGpu = local;
        // Hardware detection can finish after the first database render.
        if (OnLaunchPage && _scoutSection == ScoutSection.Overview && _scoutData is not null)
            RenderDatabase();
        RefreshVisiblePreview();
    }

    private string _compactFps = "";

    private void PositionSelectedFps()
    {
        bool active = OnLaunchPage && _compactFps.Length > 0;
        bool full = active && SelectedFps.Width >= 180;
        SelectedFps.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
        // Keep the compact readout when the normal hover hint is suppressed.
        BuildsTitle.Visibility = ScaledContent.Height >= (active && !full ? 285 : 390)
            ? Visibility.Visible : Visibility.Collapsed;
        BuildsTitle.Text = active && !full ? _compactFps :
            _text.Get(_frameSettings.EnableFps && BuildChoices.Children.Count > 0 ? "shellVersionsPreview" : "shellVersions");
    }

    private void RefreshSelectedFps()
    {
        string repo = _homeRepository;
        if (!OnLaunchPage || !_frameSettings.EnableFps || repo.Length == 0 || repo == CustomRepositoryId)
        {
            _compactFps = SelectedKind.Text = SelectedRate.Text = SelectedSource.Text = "";
            PositionSelectedFps();
            return;
        }
        string name = RepositoryPickerPanel.SelectedVersion;
        if (name.Length == 0) name = _settingsSession.Current.FindInstalled(repo)?.Version ?? "";
        string gpu = string.IsNullOrWhiteSpace(_frameSettings.GpuOverride) ? _localGpu : _frameSettings.GpuOverride.Trim();
        var snapshot = _portWatchClient?.Current;
        var (version, device) = PortWatchParser.ForPreview(snapshot, repo, name, gpu);
        var project = snapshot?.SiteStats?.Repos.FirstOrDefault(row => SameId(row.Repo, repo));
        double? estimate = version?.Estimate(gpu);
        double? rate = estimate ?? version?.Average ?? device?.AvgFps ?? project?.AvgFps;
        string kind = rate is not > 0 ? "dockEmpty" : estimate.HasValue ? "dockEstimate"
            : version != null ? "frameAverage" : device != null ? "dockDevice" : "dockRepo";
        string source = kind switch
        {
            "dockEstimate" or "dockDevice" => gpu,
            "frameAverage" => string.Format(_text.Get("frameSamples"), version!.Samples),
            "dockRepo" => RepositoryColors.Label(repo),
            _ => ""
        };
        SelectedKind.Text = _text.Get(kind);
        if (rate > 0 && snapshot?.PreviewFromCache(repo, kind == "dockDevice" ? device : null) == true)
            SelectedKind.Text += " · " + _text.Get("frameCached");
        SelectedRate.Text = rate > 0 ? $"{(estimate.HasValue ? "≈ " : "")}{rate:0.#} FPS" : "";
        SelectedSource.Text = source;
        _compactFps = $"{SelectedRate.Text}  {SelectedKind.Text}".Trim();
        AutomationProperties.SetName(SelectedFps, $"{repo} {name} {_compactFps} {source}");
        PositionSelectedFps();
    }

    private void RefreshVisiblePreview()
    {
        if (!_closed) RefreshSelectedFps();
        if (_closed || _frameClosing || _readingPreview || FramePreview.Visibility != Visibility.Visible) return;
        DisplayFramePreview();
    }

    private void InitializeFramePreview()
    {
        BindFramePreview(RepositoryPicker.FocusTargetButton);
        BindFramePreview(SavePickerButton);
        RepositoryPickerPanel.VersionRowChanged += (row, bind) =>
        {
            if (ReferenceEquals(row, _frameAnchor)) HideFramePreview();
            BindFramePreview(row, bind);
        };
        RepositoryPickerPanel.PreviewInvalidated += HideFramePreview;
        RepositoryPickerPanel.Dismissed += (_, _) => HideFramePreview();
        RepositoryPickerPanel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => HideFramePreview());
        Root.PreviewKeyDown += (_, args) =>
        {
            if (args.Handled || _frameAnchor is null) return;
            if (args.Key is VirtualKey.PageDown or VirtualKey.PageUp && _frameAnchor.FocusState == FocusState.Keyboard
                && FramePreview.Visibility == Visibility.Visible && FrameScroll.ScrollableHeight > 0)
            {
                double delta = Math.Max(20, FrameScroll.ViewportHeight - 20) * (args.Key == VirtualKey.PageUp ? -1 : 1);
                FrameScroll.ChangeView(null, Math.Clamp(FrameScroll.VerticalOffset + delta, 0, FrameScroll.ScrollableHeight), null, true);
                args.Handled = true;
                return;
            }
            if (args.Key != VirtualKey.Escape) return;
            args.Handled = FramePreview.Visibility == Visibility.Visible;
            HideFramePreview();
        };
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            if (!_readingPreview) HideFramePreview();
        }), true);
        FramePreview.PointerEntered += (_, _) =>
        {
            _readingPreview = true;
            _frameClosing = false;
            _frameDelay?.Stop();
        };
        FramePreview.PointerExited += (_, _) =>
        {
            _readingPreview = false;
            CloseFramePreviewSoon();
        };
    }

    private void BindFramePreview(Control control, bool bind = true)
    {
        control.PointerEntered -= PreviewEnter;
        control.PointerExited -= PreviewLeave;
        control.GotFocus -= PreviewFocus;
        control.LostFocus -= PreviewBlur;
        control.Unloaded -= PreviewUnload;
        control.Holding -= PreviewHold;
        if (!bind) return;
        control.PointerEntered += PreviewEnter;
        control.PointerExited += PreviewLeave;
        control.GotFocus += PreviewFocus;
        control.LostFocus += PreviewBlur;
        control.Unloaded += PreviewUnload;
        control.IsHoldingEnabled = true;
        control.Holding += PreviewHold;
    }

    private void PreviewEnter(object sender, PointerRoutedEventArgs args) => QueueFramePreview((Control)sender);
    private void PreviewLeave(object sender, PointerRoutedEventArgs args)
    {
        if (ReferenceEquals(sender, _frameAnchor) && _frameAnchor?.FocusState != FocusState.Keyboard) CloseFramePreviewSoon();
    }
    private void PreviewFocus(object sender, RoutedEventArgs args)
    {
        if (sender is Control { FocusState: FocusState.Keyboard } control) QueueFramePreview(control);
    }
    private void PreviewBlur(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, _frameAnchor) && !_readingPreview) HideFramePreview();
    }
    private void PreviewUnload(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, _frameAnchor)) HideFramePreview();
    }
    private void PreviewHold(object sender, HoldingRoutedEventArgs args)
    {
        if (args.HoldingState != Microsoft.UI.Input.HoldingState.Started) return;
        QueueFramePreview((Control)sender);
        args.Handled = _frameAnchor is not null;
    }

    private BuildTarget? PreviewTarget(Control anchor)
    {
        if (!_frameSettings.EnableFps || SavePickerPanel.IsOpen || _visiblePage is not (ShellPage.Home or ShellPage.Launch)) return null;
        if (anchor == RepositoryPicker.FocusTargetButton)
        {
            if (RepositoryPicker.IsOpen || _homeRepository.Length == 0 || _homeRepository == CustomRepositoryId) return null;
            string version = RepositoryPickerPanel.SelectedVersion;
            if (version.Length == 0) version = _settingsSession.Current.FindInstalled(_homeRepository)?.Version ?? "";
            return version.Length > 0 ? new(_homeRepository, version) : null;
        }
        if (anchor is Button { Tag: BuildTarget versionTarget } && OnLaunchPage && !RepositoryPicker.IsOpen)
            return versionTarget;
        if (anchor is ListViewItem { Content: LauncherRepositoryPickerItem { IsVersionItem: true } item } && RepositoryPicker.IsOpen)
            return new(item.Repo, item.Version);
        return null;
    }

    private void QueueFramePreview(Control anchor)
    {
        if (anchor == _frameAnchor && FramePreview.Visibility == Visibility.Visible)
        {
            _frameClosing = false;
            _frameDelay?.Stop();
            return;
        }
        HideFramePreview();
        if (!anchor.IsLoaded || _closed || (anchor != SavePickerButton && PreviewTarget(anchor) is null)) return;
        _frameAnchor = anchor;
        SchedulePreview(false);
    }

    private void SchedulePreview(bool close)
    {
        _frameClosing = close;
        if (_frameDelay is null)
        {
            _frameDelay = DispatcherQueue.CreateTimer();
            _frameDelay.IsRepeating = false;
            _frameDelay.Tick += (_, _) =>
            {
                if (_frameClosing) HideFramePreview();
                else DisplayFramePreview();
            };
        }
        _frameDelay.Stop();
        _frameDelay.Interval = TimeSpan.FromMilliseconds(close ? 240 : 180);
        _frameDelay.Start();
    }

    private void CloseFramePreviewSoon()
    {
        if (_readingPreview || _frameAnchor is null) return;
        if (FramePreview.Visibility == Visibility.Visible) SchedulePreview(true);
        else HideFramePreview();
    }

    private void HideFramePreview()
    {
        _frameDelay?.Stop();
        _frameAnchor = null;
        _frameClosing = _readingPreview = false;
        FramePreview.Visibility = Visibility.Collapsed;
    }

    private void DisplayFramePreview()
    {
        if (_frameAnchor is not { IsLoaded: true, ActualWidth: > 0 } anchor || _closed || _startupHomePending ||
            _themePlaybackHidesCaption || _launchLoadingScreenOpen || _hiddenInTray || _hostWindowState.IsMinimized ||
            PreferencesPane.IsOpen || ParamsFlyout.IsOpen || ConsolePane.IsOpen || AiChatDrawer.IsOpen || SavePickerPanel.IsOpen)
        {
            HideFramePreview();
            return;
        }
        var rect = anchor.TransformToVisual(Root).TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        if (rect.Bottom <= TitleBarContainer.ActualHeight || rect.Y >= Root.ActualHeight || rect.Right <= 0 || rect.X >= Root.ActualWidth)
        {
            HideFramePreview();
            return;
        }
        bool save = anchor == SavePickerButton;
        if (save && _visiblePage == ShellPage.Home && !RepositoryPicker.IsOpen)
            RenderSavePreview();
        else if (!save && PreviewTarget(anchor) is { } target)
            RenderFrameStats(target, _portWatchClient?.Current);
        else
        {
            HideFramePreview();
            return;
        }
        FrameBody.Visibility = save ? Visibility.Collapsed : Visibility.Visible;
        SavePreviewBody.Visibility = save ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetAutomationId(FramePreview, save ? "HomeSavePreview" : "VersionFpsPreview");
        PlaceFramePreview(anchor, rect);
        if (FramePreview.Visibility != Visibility.Visible) return;
        if (anchor.FocusState == FocusState.Keyboard && FrameworkElementAutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            FrameworkElementAutomationPeer.CreatePeerForElement(FramePreview)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void PlaceFramePreview(Control anchor, Rect rect)
    {
        const double edge = 10, gap = 9;
        double top = TitleBarContainer.ActualHeight, bottom = Root.ActualHeight - edge;
        double right = Root.ActualWidth - edge;
        FramePreview.Width = Math.Min(308, Math.Max(0, right - edge));
        FramePreview.MaxHeight = Math.Max(0, bottom - top);
        FramePreview.Margin = new Thickness(0);
        FramePreview.Padding = new Thickness(15, 12, 15, 12);
        FrameBody.Spacing = FrameGpu.Spacing = 4;
        FrameRate.FontSize = 26;
        if (FramePreview.Visibility != Visibility.Visible)
        {
            FramePreview.Visibility = Visibility.Visible;
            FrameScroll.ChangeView(null, 0, null, true);
        }
        FramePreview.Measure(new Size(FramePreview.Width, FramePreview.MaxHeight));
        var card = FramePreview.DesiredSize;
        bool home = _visiblePage == ShellPage.Home && (anchor == SavePickerButton || anchor == RepositoryPicker.FocusTargetButton);
        if (home && rect.Top - top >= card.Height + gap)
        {
            double left = anchor == SavePickerButton ? rect.Right - card.Width : rect.Left;
            FramePreview.Margin = new Thickness(Math.Clamp(left, edge, Math.Max(edge, right - card.Width)),
                rect.Top - gap - card.Height, 0, 0);
            return;
        }
        bool strip = anchor.Tag is BuildTarget;
        // Hold a single position alongside the version strip while comparing builds.
        Rect row = strip ? BuildChoices.TransformToVisual(Root).TransformBounds(
            new Rect(0, 0, BuildChoices.ActualWidth, BuildChoices.ActualHeight)) : rect;
        double x = row.Right + gap;
        double y = strip ? row.Bottom - card.Height : row.Y + (row.Height - card.Height) / 2;
        if (strip && HomeMenu.Visibility == Visibility.Visible)
        {
            var commands = HomeMenu.TransformToVisual(Root).TransformBounds(
                new Rect(0, 0, HomeMenu.ActualWidth, HomeMenu.ActualHeight));
            x = Math.Max(x, commands.Right + gap);
        }
        if (x + card.Width > right)
        {
            // Use the whole strip as the exclusion area first, then the focused
            // item. Never clamp a large preview back over the pointer or focus.
            double above = row.Top - gap - top, below = bottom - row.Bottom - gap;
            if (row.Left >= card.Width + gap + edge && !strip)
                x = row.Left - gap - card.Width;
            else if (above >= card.Height)
            {
                x = row.Left;
                y = row.Top - gap - card.Height;
            }
            else if (rect.Right + gap + card.Width <= right)
                x = rect.Right + gap;
            else if (rect.Left >= card.Width + gap + edge)
                x = rect.Left - gap - card.Width;
            else
            {
                // Last resort on short windows and with large accessibility text.
                // Show the card in the larger gap and keep all details scrollable.
                double room = Math.Max(above, below);
                if (room < 64) { HideFramePreview(); return; }
                FramePreview.Padding = new Thickness(12, 6, 12, 6);
                FrameBody.Spacing = FrameGpu.Spacing = 2;
                FrameRate.FontSize = 23;
                FramePreview.MaxHeight = Math.Min(room, FramePreview.MaxHeight);
                FramePreview.Measure(new Size(FramePreview.Width, FramePreview.MaxHeight));
                card = FramePreview.DesiredSize;
                x = row.Left;
                y = above >= below ? row.Top - gap - card.Height : row.Bottom + gap;
            }
        }
        FramePreview.Margin = new Thickness(
            Math.Clamp(x, edge, Math.Max(edge, right - card.Width)),
            Math.Clamp(y, top, Math.Max(top, bottom - card.Height)), 0, 0);
    }

    private void RenderSavePreview()
    {
        bool available = CanPickHomeSave();
        var choice = available ? _continueSave.Featured : null;
        var entry = choice is null ? null : SaveEntry(choice);
        SavePreviewTitle.Text = entry is null ? _text.Get("continueSavePickSlot") :
            entry.Subtitle.Length == 0 ? entry.Heading : $"{entry.Heading}  ·  {entry.Subtitle}";
        SavePreviewGroup.Text = choice is null ? "" : $"{choice.Label}  ·  {choice.Slot.SizeLabel.Replace(' ', ' ')}";
        SavePreviewGroup.Visibility = choice is null ? Visibility.Collapsed : Visibility.Visible;
        SavePreviewPercent.Text = entry?.ProgressLabel ?? "";
        SavePreviewPercent.Visibility = SavePreviewPercent.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SavePreviewDetails.Text = choice is null ? (available ? SaveSummary() : _text.Get("homeSaveEmpty")) :
            choice.IsActive ? string.Format(_text.Get("homeSavePending"), SlotLabel(choice.Slot)) + "\n" + choice.Slot.ModifiedLabel :
                string.Format(_text.Get("homeSaveModified"), choice.Slot.ModifiedLabel);
        ApplyPreviewStyle(_homeRepository, SavePreviewPercent);
        AutomationProperties.SetName(FramePreview, string.Join(" ", SavePreviewTitle.Text, SavePreviewGroup.Text,
            SavePreviewPercent.Text, SavePreviewDetails.Text));
    }

    private void ApplyPreviewStyle(string repo, TextBlock value)
    {
        var accent = _horizonEnabled && !HasChosenAccent && repo.Length > 0 ? RepositoryColors.Highlight(repo, _shellPalette.IsDark) : _shellPalette.AccentStrong;
        var surface = _highContrast ? _shellPalette.Surface : LauncherPalette.Mix(_shellPalette.Surface, accent, .046);
        FramePreview.Background = new SolidColorBrush(surface);
        value.Foreground = new SolidColorBrush(LauncherPalette.ReadableAccent(accent, surface, _shellPalette.Text));
        LauncherWidgetsSurface.SetPreviewSkinStyle(FramePreview, value,
            EffectiveWidgetStyle, _shellPalette, _highContrast, _skinPolicy.Radius);
    }

    private void RenderFrameStats(BuildTarget target, PortWatchSnapshot? snapshot)
    {
        string gpu = string.IsNullOrWhiteSpace(_frameSettings.GpuOverride) ? _localGpu : _frameSettings.GpuOverride.Trim();
        var (version, reference) = PortWatchParser.ForPreview(snapshot, target.Repo, target.Name, gpu);
        ApplyPreviewStyle(target.Repo, FrameRate);
        FrameVersion.Text = $"{target.Repo}  ·  {target.Name}";
        FrameKind.Text = _text.Get(version is null ? "frameNoSamples" : "frameAverage");
        if (version is null && reference is null && snapshot?.SiteStats?.Repos
            .FirstOrDefault(row => SameId(row.Repo, target.Repo))?.AvgFps is double average && average > 0)
            FrameKind.Text += $"\n{_text.Get("dockRepo")}  ·  {average:0.#} FPS";
        if (snapshot?.PreviewFromCache(target.Repo, reference) == true)
            FrameKind.Text += "  ·  " + _text.Get("frameCached");
        FrameNumbers.Visibility = FrameStats.Visibility = version is not null ? Visibility.Visible : Visibility.Collapsed;
        FrameRate.Text = version is null ? string.Empty : $"{version.Average:0.#} FPS";
        FrameLow.Text = version?.Low1 is double low ? $"1% Low  {low:0.#}" : "";
        FrameStats.Text = version is null ? "" : string.Format(_text.Get("frameSamples"), version.Samples);
        if (version is { Machines: > 0 }) FrameStats.Text += "  ·  " + string.Format(_text.Get("frameDevices"), version.Machines);
        double? estimate = version?.Estimate(gpu);
        bool hasDevice = estimate is not null || reference is not null;
        FrameGpu.Visibility = hasDevice ? Visibility.Visible : Visibility.Collapsed;
        FrameDevice.Text = hasDevice ? gpu : "";
        FrameEstimate.Foreground = FrameRate.Foreground;
        FrameEstimate.Visibility = estimate.HasValue ? Visibility.Visible : Visibility.Collapsed;
        FrameEstimate.Text = estimate.HasValue ? string.Format(_text.Get("frameEstimate"), estimate.Value) : "";
        FrameReference.Visibility = reference is null ? Visibility.Collapsed : Visibility.Visible;
        FrameReference.Text = reference is null ? "" : string.Format(_text.Get("frameGpuAverage"), reference.AvgFps, reference.Samples);
        AutomationProperties.SetName(FramePreview, string.Join(" ", FrameVersion.Text, FrameKind.Text,
            FrameRate.Text, FrameLow.Text, FrameStats.Text, FrameDevice.Text, FrameEstimate.Text, FrameReference.Text));
    }
}
