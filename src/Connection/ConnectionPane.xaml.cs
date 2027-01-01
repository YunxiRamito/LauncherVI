using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class ConnectionPane : UserControl
{
    private readonly Control[] _allStops;
    private LauncherConnectionSettings _settings;
    private LauncherText? _text;
    private CancellationTokenSource? _probeCancellation;
    private Task _probeTask = Task.CompletedTask;
    private CancellationTokenSource? _siteProbeCancellation;
    private Task _siteProbeTask = Task.CompletedTask;
    private CancellationTokenSource? _quotaCancellation;
    private Task _quotaTask = Task.CompletedTask;
    private Storyboard? _quotaAnimation;
    private bool _quotaActive;
    private long _quotaRouteVersion;
    private Storyboard? _entranceStoryboard;
    private Storyboard? _proxyStoryboard;
    private bool _loading = true;
    private bool _reduceMotion;
    private bool _startupProbeStarted;
    private bool _customPanelPresented;
    private bool _probeFailed;
    private bool _siteProbeFailed;
    private string[]? _catalogStatusKeys;

    internal event EventHandler? OpenUpdateSourcesRequested;

    private WindowSettings? _windowSettings;

    internal void AttachServices(WindowSettings settings)
    {
        _windowSettings = settings;
        RefreshUpdateSourceSummary();
    }

    public ConnectionPane()
    {
        InitializeComponent();
        _settings = LauncherConnectionRuntime.Settings;
        _allStops = [SiteSourceSelector, SiteLatencyButton, SiteAutomaticToggle,
            SourceSelector, LatencyButton, OpenUpdateSourcesButton, DirectRadio, SystemRadio, CustomRadio,
            ProtocolSelector, HostBox, PortBox, DownloadToggle, WebsiteToggle];
        Loaded += Pane_Loaded;
        Unloaded += Pane_Unloaded;
        SizeChanged += (_, _) => UpdateAddressLayout();
        ProtocolSelector.SelectedIndex = (int)_settings.ProxyProtocol;
        RefreshFromRuntime();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        string Get(string key) => LauncherConnectionText.Get(text.Language, key);
        SiteRouteTitle.Text = Get("siteRouteTitle");
        SiteRouteHint.Text = Get("siteRouteHint");
        ToolTipService.SetToolTip(SiteLatencyButton, Get("siteRunTest"));
        AutomationProperties.SetName(SiteLatencyButton, Get("siteRunTest"));
        SiteAutoTitle.Text = Get("autoTitle");
        AutomationProperties.SetName(SiteAutomaticToggle, SiteAutoTitle.Text);
        AutomationProperties.SetLabeledBy(SiteAutomaticToggle, SiteAutoTitle);
        AutomationProperties.SetLabeledBy(SiteSourceSelector, SiteRouteTitle);
        RouteTitle.Text = Get("routeTitle");
        RouteHint.Text = Get("routeHint");
        ToolTipService.SetToolTip(LatencyButton, Get("runTest"));
        AutomationProperties.SetName(LatencyButton, Get("runTest"));
        ProxyTitle.Text = Get("proxyTitle");
        ProxyHint.Text = Get("proxyHint");
        DirectRadio.Content = Get("proxyDisabled");
        SystemRadio.Content = Get("proxySystem");
        CustomRadio.Content = Get("proxyCustom");
        ProtocolLabel.Text = Get("proxyProtocol");
        HostLabel.Text = Get("proxyHost");
        PortLabel.Text = Get("proxyPort");
        HostBox.PlaceholderText = "127.0.0.1";
        PortBox.PlaceholderText = "7890";
        DownloadTitle.Text = Get("proxyDownloads");
        DownloadHint.Text = Get("proxyDownloadsHint");
        WebsiteTitle.Text = Get("proxyWebsite");
        WebsiteHint.Text = Get("proxyWebsiteHint");
        AutomationProperties.SetName(DownloadToggle, DownloadTitle.Text);
        AutomationProperties.SetLabeledBy(DownloadToggle, DownloadTitle);
        AutomationProperties.SetName(WebsiteToggle, WebsiteTitle.Text);
        AutomationProperties.SetLabeledBy(WebsiteToggle, WebsiteTitle);
        AutomationProperties.SetLabeledBy(SourceSelector, RouteTitle);
        AutomationProperties.SetLabeledBy(ProtocolSelector, ProtocolLabel);
        AutomationProperties.SetLabeledBy(HostBox, HostLabel);
        AutomationProperties.SetLabeledBy(PortBox, PortLabel);
        if (InvalidAddress.Visibility == Visibility.Visible)
            ShowInvalidAddress();
        if (SaveStatus.Visibility == Visibility.Visible)
            SetSaveStatus(Get("saveError"));
        RefreshSiteSourceOptions();
        RefreshSourceOptions();
        RefreshUpdateSourceSummary();
        UpdateProxyRouteSummary();
        UpdateSiteTestStatus();
        UpdateTestStatus();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        ((SolidColorBrush)Resources["ConnectionCardBrush"]).Color = ((SolidColorBrush)surface).Color;
        ((SolidColorBrush)Resources["ConnectionLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["ConnectionTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["ConnectionMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["ConnectionFocusBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["ConnectionFocusHaloBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
    }

    internal void RefreshFromRuntime()
    {
        _settings = LauncherConnectionRuntime.Settings.Normalize();
        _loading = true;
        SiteAutomaticToggle.IsOn = _settings.AutomaticSiteSource;
        DirectRadio.IsChecked = _settings.ProxyMode == LauncherProxyMode.Disabled;
        SystemRadio.IsChecked = _settings.ProxyMode == LauncherProxyMode.System;
        CustomRadio.IsChecked = _settings.ProxyMode == LauncherProxyMode.Custom;
        ProtocolSelector.SelectedIndex = (int)_settings.ProxyProtocol;
        HostBox.Text = _settings.ProxyHost;
        PortBox.Text = _settings.ProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        DownloadToggle.IsOn = _settings.ProxyDownloads;
        WebsiteToggle.IsOn = _settings.ProxyWebsite;
        RefreshSiteSourceOptions();
        RefreshSourceOptions();
        RefreshUpdateSourceSummary();
        UpdateProxyRouteSummary();
        UpdateCustomPanel(animated: false);
        _loading = false;
        UpdateSiteTestStatus();
        UpdateTestStatus();
    }

    internal void AnimateEntrance(bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
        _quotaActive = true;
        RefreshSourceOptions();
        RefreshUpdateSourceSummary();
        UpdateProxyRouteSummary();
        _entranceStoryboard?.Stop();
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            foreach (Border card in new[] { SiteSourceCard, SourceCard, LauncherUpdateSourceCard, ProxyCard })
                card.Opacity = 1;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        AddEntrance(storyboard, PaneBody, "Opacity", 0, 1, 0, 240);
        AddEntrance(storyboard, PaneMotion, "Y", 8, 0, 0, 300);
        AddEntrance(storyboard, SiteSourceCard, "Opacity", 0, 1, 30, 210);
        AddEntrance(storyboard, SourceCard, "Opacity", 0, 1, 65, 210);
        AddEntrance(storyboard, LauncherUpdateSourceCard, "Opacity", 0, 1, 85, 210);
        AddEntrance(storyboard, ProxyCard, "Opacity", 0, 1, 105, 210);
        _entranceStoryboard = storyboard;
        storyboard.Begin();
    }

    internal Control[] FocusStops() => _allStops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible &&
        (control is not FrameworkElement element || element.IsTabStop)).ToArray();

    internal Control? FindField(object? focused)
    {
        var stops = FocusStops();
        for (var element = focused as DependencyObject; element is not null && !ReferenceEquals(element, this);
             element = VisualTreeHelper.GetParent(element))
            if (element is Control control && stops.Contains(control))
                return control;
        return null;
    }

    internal Control? FindAdjacent(Control current, int direction)
    {
        var stops = FocusStops();
        var index = Array.IndexOf(stops, current);
        var target = index + direction;
        return index >= 0 && target >= 0 && target < stops.Length ? stops[target] : null;
    }

    internal ComboBox? OpenComboBox => new[] { SiteSourceSelector, SourceSelector, ProtocolSelector }.FirstOrDefault(combo => combo.IsDropDownOpen);

    internal Task CancelPendingProbe()
    {
        var tasks = new List<Task>(3);
        _quotaActive = false;
        _quotaAnimation?.Stop();
        _quotaAnimation = null;
        CcQuotaPanel.Visibility = Visibility.Collapsed;
        if (_quotaCancellation is not null)
        {
            _quotaCancellation.Cancel();
            tasks.Add(_quotaTask);
        }
        if (_probeCancellation is not null)
        {
            _probeCancellation.Cancel();
            UpdateTestStatus();
            tasks.Add(_probeTask);
        }
        if (_siteProbeCancellation is not null)
        {
            _siteProbeCancellation.Cancel();
            UpdateSiteTestStatus();
            tasks.Add(_siteProbeTask);
        }
        return tasks.Count == 0 ? Task.CompletedTask : Task.WhenAll(tasks);
    }

    private void Pane_Loaded(object sender, RoutedEventArgs args)
    {
        LauncherOnlineStatus.Changed += RefreshQuotaOnAccountRouteChange;
#if DEBUG
        // The settings pane loads with the shell, even when it isn't visible.
        // Its live latency probes must not overwrite the isolated UI fixture.
        if (LauncherSingleInstance.NotificationProbe &&
            Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE") is "offline" or "limited" or "graphics")
            return;
#endif
        if (Visibility == Visibility.Visible)
        {
            _quotaActive = true;
            RefreshCcQuota();
        }
        if (_startupProbeStarted)
            return;
        _startupProbeStarted = true;
        StartSiteLatencyProbe();
        StartLatencyProbe();
    }

    private void Pane_Unloaded(object sender, RoutedEventArgs args)
    {
        LauncherOnlineStatus.Changed -= RefreshQuotaOnAccountRouteChange;
        _ = CancelPendingProbe();
    }

    private void RefreshQuotaOnAccountRouteChange() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_quotaRouteVersion != LauncherOnlineStatus.Current.AccountRouteVersion) RefreshCcQuota();
    });

    private void RefreshSiteSourceOptions()
    {
        if (SiteSourceSelector is null)
            return;
        bool wasLoading = _loading;
        _loading = true;
        var decision = LauncherConnectionRuntime.SiteRouteDecision;
        var displayed = decision.EffectiveSource;
        var routes = LauncherSiteRoutes.All;
        bool canUpdateInPlace = SiteSourceSelector.Items.Count == routes.Count;
        if (canUpdateInPlace)
        {
            for (int i = 0; i < routes.Count; i++)
            {
                if (SiteSourceSelector.Items[i] is not ComboBoxItem existing ||
                    existing.Tag is not LauncherSiteSource tag || tag != routes[i].Source)
                {
                    canUpdateInPlace = false;
                    break;
                }
            }
        }

        ComboBoxItem? selected = null;
        if (canUpdateInPlace)
        {
            for (int i = 0; i < routes.Count; i++)
            {
                var route = routes[i];
                var item = (ComboBoxItem)SiteSourceSelector.Items[i];
                var baseLabel = route.Source == LauncherSiteSource.IpDirect ? Text("siteIpDirectLabel") : route.Label;
                var status = FormatSiteProbe(route.Source);
                var label = LauncherConnectionRuntime.HasSiteProbeResults || _siteProbeFailed ? $"{baseLabel} · {status}" : baseLabel;
                if (!Equals(item.Content, label))
                    item.Content = label;
                AutomationProperties.SetName(item, label);
                if (route.Source == displayed)
                    selected = item;
            }
        }
        else
        {
            SiteSourceSelector.Items.Clear();
            foreach (var route in routes)
            {
                var baseLabel = route.Source == LauncherSiteSource.IpDirect ? Text("siteIpDirectLabel") : route.Label;
                var status = FormatSiteProbe(route.Source);
                var label = LauncherConnectionRuntime.HasSiteProbeResults || _siteProbeFailed ? $"{baseLabel} · {status}" : baseLabel;
                var item = new ComboBoxItem { Content = label, Tag = route.Source };
                AutomationProperties.SetName(item, label);
                SiteSourceSelector.Items.Add(item);
                if (route.Source == displayed)
                    selected = item;
            }
        }
        if (!ReferenceEquals(SiteSourceSelector.SelectedItem, selected))
            SiteSourceSelector.SelectedItem = selected;
        SiteSourceSelector.IsEnabled = !decision.Automatic;
        string hint = decision.Automatic ? Text(decision.Measured ? "autoLockedHint" : "autoFallbackHint") : string.Empty;
        SiteAutoHint.Text = hint;
        SiteAutoHint.Visibility = decision.Automatic ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(SiteSourceSelector, hint);
        _loading = wasLoading;
    }

    private string FormatSiteProbe(LauncherSiteSource source)
    {
        if (_siteProbeFailed)
            return Text("testUnavailable");
        if (!LauncherConnectionRuntime.HasSiteProbeResults)
            return Text("testNotRun");
        if (!LauncherConnectionRuntime.LastSiteProbeResults.TryGetValue(source, out var result))
            return Text("testUnavailable");
        return result.State switch
        {
            LauncherProbeState.Reachable => $"{result.Milliseconds} ms",
            LauncherProbeState.TimedOut => Text("testTimeout"),
            _ => Text("testUnavailable")
        };
    }

    private void UpdateSiteTestStatus()
    {
        if (_text is null || SiteTestStatus is null)
            return;
        if (_siteProbeCancellation is { IsCancellationRequested: false })
        {
            SiteTestStatus.Text = Text("siteTestInProgress");
            SiteTestStatus.Visibility = Visibility.Visible;
        }
        else if (_siteProbeFailed)
        {
            SiteTestStatus.Text = Text("testUnavailable");
            SiteTestStatus.Visibility = Visibility.Visible;
        }
        else if (LauncherConnectionRuntime.HasSiteProbeResults)
        {
            var available = LauncherConnectionRuntime.LastSiteProbeResults.Values.Count(result => result.State == LauncherProbeState.Reachable);
            SiteTestStatus.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, Text("siteTestComplete"), available, LauncherSiteRoutes.All.Count);
            if (_catalogStatusKeys is { Length: 3 } keys)
                SiteTestStatus.Text += Environment.NewLine + string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    Text("catalogStatus"), Text(keys[0]), Text(keys[1]), Text(keys[2]));
            SiteTestStatus.Visibility = Visibility.Visible;
        }
        else
        {
            SiteTestStatus.Text = Text("testNotRun");
            SiteTestStatus.Visibility = Visibility.Visible;
        }
    }

    private void RefreshSourceOptions()
    {
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            var decision = LauncherConnectionRuntime.RouteDecision;
            // Keep item identities stable during selection and asynchronous latency updates.
            // A probe can change the preferred source, never the user's selected mode.
            SetLabel(AutomaticOption, Text("downloadAuto"));
            foreach (var route in LauncherConnectionRoutes.All)
            {
                var item = route.Source == LauncherConnectionSource.Cc ? CcOption : R2Option;
                var label = LauncherConnectionRuntime.HasProbeResults || _probeFailed
                    ? $"{route.Label} · {FormatProbe(route.Source)}" : route.Label;
                SetLabel(item, label);
            }
            var selected = decision.Automatic ? AutomaticOption
                : decision.ManualSource == LauncherConnectionSource.Cc ? CcOption : R2Option;
            if (!ReferenceEquals(SourceSelector.SelectedItem, selected))
                SourceSelector.SelectedItem = selected;
            string source = decision.EffectiveSource == LauncherConnectionSource.Cc ? "CC" : "R2";
            SourceHint.Text = string.Format(Text(decision.Automatic ? "downloadAutoHint" : "downloadManualHint"), source);
            AutomationProperties.SetHelpText(SourceSelector, SourceHint.Text);
        }
        finally { _loading = wasLoading; }

        static void SetLabel(ComboBoxItem item, string label)
        {
            if (Equals(item.Content, label)) return;
            item.Content = label;
            AutomationProperties.SetName(item, label);
        }

        RefreshCcQuota();
    }

    private void RefreshCcQuota()
    {
        // The connection pane is loaded with the shell even while settings are closed.
        if (!_quotaActive || !IsLoaded || Visibility != Visibility.Visible) return;
        _quotaRouteVersion = LauncherOnlineStatus.Current.AccountRouteVersion;
        var previous = _quotaCancellation;
        _quotaCancellation = null;
        previous?.Cancel();
        var decision = LauncherConnectionRuntime.RouteDecision;
        bool show = decision.EffectiveSource == LauncherConnectionSource.Cc;
        ShowCcQuota(show);
        if (!show) return;

        CcQuotaProgress.Visibility = CcQuotaHint.Visibility = Visibility.Collapsed;
        if (LauncherOnlineStatus.ManualOffline)
        {
            CcQuotaUsage.Text = Text("quotaOffline");
            return;
        }
        CcQuotaUsage.Text = Text("quotaLoading");
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(LauncherOnlineStatus.NetworkToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(10));
        _quotaCancellation = cancellation;
        _quotaTask = LoadCcQuotaAsync(cancellation, decision.Automatic);
    }

    private void ShowCcQuota(bool show)
    {
        if (_quotaAnimation is null && show == (CcQuotaPanel.Visibility == Visibility.Visible)) return;
        _quotaAnimation?.Stop();
        _quotaAnimation = null;
        CcQuotaPanel.Opacity = 1;
        CcQuotaPanel.Visibility = show || !_reduceMotion ? Visibility.Visible : Visibility.Collapsed;
        if (_reduceMotion) return;

        var animation = _quotaAnimation = new Storyboard();
        AddEntrance(animation, CcQuotaPanel, "Opacity", show ? 0 : 1, show ? 1 : 0, 0, show ? 180 : 140);
        animation.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_quotaAnimation, animation)) return;
            _quotaAnimation = null;
            if (!show) CcQuotaPanel.Visibility = Visibility.Collapsed;
            animation.Stop();
        };
        animation.Begin();
    }

    private async Task LoadCcQuotaAsync(CancellationTokenSource cancellation, bool automatic)
    {
        bool Current() => ReferenceEquals(cancellation, _quotaCancellation) && _quotaActive &&
            _quotaRouteVersion == LauncherOnlineStatus.Current.AccountRouteVersion &&
            IsLoaded && Visibility == Visibility.Visible &&
            LauncherConnectionRuntime.RouteDecision.EffectiveSource == LauncherConnectionSource.Cc;
        string alternative = Text(automatic ? "quotaAutomatic" : "quotaManual");
        try
        {
            // Coalesce rapid changes to the source, proxy address or language.
            await Task.Delay(180, cancellation.Token);
            var quota = await RepositoryDownloadRoutes.GetQuotaAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!Current()) return;
            if (quota.LimitBytes <= 0 || quota.UsedBytes < 0)
                throw new InvalidDataException();
            CcQuotaUsage.Text = string.Format(Text("quotaUsage"),
                QuotaSize(quota.UsedBytes), QuotaSize(quota.LimitBytes));
            CcQuotaProgress.Value = Math.Clamp(100d * quota.UsedBytes / quota.LimitBytes, 0, 100);
            CcQuotaProgress.Visibility = Visibility.Visible;
            var reset = quota.ResetAt.ToOffset(TimeSpan.FromHours(8));
            string hint = string.Format(Text("quotaReset"), reset.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
            CcQuotaHint.Text = quota.RemainingBytes <= 0
                ? $"{Text("quotaExhausted")} {alternative} {hint}" : hint;
            CcQuotaHint.Visibility = Visibility.Visible;
        }
        catch (Exception)
        {
            if (!Current()) return;
            if (LauncherOnlineStatus.ManualOffline)
            {
                CcQuotaUsage.Text = Text("quotaOffline");
                return;
            }
            CcQuotaUsage.Text = Text("quotaUnavailable");
            CcQuotaHint.Text = alternative;
            CcQuotaHint.Visibility = Visibility.Visible;
        }
        finally
        {
            if (ReferenceEquals(cancellation, _quotaCancellation)) _quotaCancellation = null;
            cancellation.Dispose();
        }
    }

    // Show both weekly tiers in decimal MB. Do not round up to an exhausted limit.
    private static string QuotaSize(long bytes) => bytes switch
    {
        >= 1_000_000 => $"{Math.Floor(bytes / 10_000m) / 100:0.##} MB",
        >= 1_000 => $"{bytes / 1_000m:0.##} kB",
        _ => $"{bytes} B"
    };

    private string FormatProbe(LauncherConnectionSource source)
    {
        if (_probeFailed)
            return Text("testUnavailable");
        if (!LauncherConnectionRuntime.HasProbeResults)
            return Text("testNotRun");
        if (!LauncherConnectionRuntime.LastProbeResults.TryGetValue(source, out var result))
            return Text("testUnavailable");
        return result.State switch
        {
            LauncherProbeState.Reachable => $"{result.Milliseconds} ms",
            LauncherProbeState.TimedOut => Text("testTimeout"),
            _ => Text("testUnavailable")
        };
    }

    private void UpdateTestStatus()
    {
        if (_text is null || TestStatus is null)
            return;
        if (_probeCancellation is { IsCancellationRequested: false })
        {
            TestStatus.Text = Text("testInProgress");
            TestStatus.Visibility = Visibility.Visible;
        }
        else if (_probeFailed)
        {
            TestStatus.Text = Text("testUnavailable");
            TestStatus.Visibility = Visibility.Visible;
        }
        else if (LauncherConnectionRuntime.HasProbeResults)
        {
            var available = LauncherConnectionRuntime.LastProbeResults.Values.Count(result => result.State == LauncherProbeState.Reachable);
            TestStatus.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, Text("testComplete"), available, LauncherConnectionRoutes.All.Count);
            TestStatus.Visibility = Visibility.Visible;
        }
        else
        {
            TestStatus.Text = Text("testNotRun");
            TestStatus.Visibility = Visibility.Visible;
        }
    }

    private void UpdateCustomPanel(bool animated)
    {
        bool proxyActive = _settings.ProxyMode != LauncherProxyMode.Disabled;
        ProxyScopePanel.Visibility = proxyActive ? Visibility.Visible : Visibility.Collapsed;
        DownloadToggle.IsEnabled = WebsiteToggle.IsEnabled = proxyActive;

        bool show = _settings.ProxyMode == LauncherProxyMode.Custom;
        bool wasPresented = _customPanelPresented;
        _proxyStoryboard?.Stop();
        _proxyStoryboard = null;
        ProtocolSelector.IsEnabled = HostBox.IsEnabled = PortBox.IsEnabled = show;
        UpdateAddressLayout();

        if (show)
        {
            _customPanelPresented = true;
            CustomPanel.Visibility = Visibility.Visible;
            if (!animated || wasPresented || _reduceMotion)
            {
                CustomPanel.Opacity = 1;
                CustomMotion.Y = 0;
                return;
            }

            CustomPanel.Opacity = 0;
            CustomMotion.Y = 6;
            var entrance = new Storyboard();
            AddEntrance(entrance, CustomPanel, "Opacity", 0, 1, 0, 180);
            AddEntrance(entrance, CustomMotion, "Y", 6, 0, 0, 220);
            _proxyStoryboard = entrance;
            entrance.Begin();
            return;
        }

        if (!wasPresented)
        {
            CustomPanel.Visibility = Visibility.Collapsed;
            CustomPanel.Opacity = 1;
            CustomMotion.Y = 0;
            return;
        }

        _customPanelPresented = false;
        if (!animated || _reduceMotion)
        {
            CustomPanel.Visibility = Visibility.Collapsed;
            CustomPanel.Opacity = 1;
            CustomMotion.Y = 0;
            return;
        }

        CustomPanel.Visibility = Visibility.Visible;
        CustomPanel.Opacity = 1;
        CustomMotion.Y = 0;
        var exit = new Storyboard();
        AddEntrance(exit, CustomPanel, "Opacity", 1, 0, 0, 140);
        AddEntrance(exit, CustomMotion, "Y", 0, -4, 0, 160);
        exit.Completed += (_, _) =>
        {
            if (_settings.ProxyMode != LauncherProxyMode.Custom && !_customPanelPresented)
            {
                CustomPanel.Visibility = Visibility.Collapsed;
                CustomPanel.Opacity = 1;
                CustomMotion.Y = 0;
            }
        };
        _proxyStoryboard = exit;
        exit.Begin();
    }

    private void UpdateAddressLayout()
    {
        bool narrow = ActualWidth < 500;
        Grid.SetRow(PortField, narrow ? 1 : 0);
        Grid.SetColumn(PortField, narrow ? 0 : 1);
        Grid.SetColumnSpan(PortField, narrow ? 2 : 1);
        PortColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(116);
    }

    private void TrySaveFromControls()
    {
        if (_loading)
            return;

        var mode = CustomRadio.IsChecked == true ? LauncherProxyMode.Custom :
            SystemRadio.IsChecked == true ? LauncherProxyMode.System : LauncherProxyMode.Disabled;
        var protocol = ProtocolSelector.SelectedIndex switch
        {
            (int)LauncherProxyProtocol.Https => LauncherProxyProtocol.Https,
            (int)LauncherProxyProtocol.Socks5 => LauncherProxyProtocol.Socks5,
            _ => LauncherProxyProtocol.Http
        };
        var current = LauncherConnectionRuntime.Settings;
        // Keep the 1.0.0 settings format. Selecting Auto preserves the last explicit source.
        var selection = SourceSelector.SelectedItem;
        var manualSource = ReferenceEquals(selection, CcOption) ? LauncherConnectionSource.Cc
            : ReferenceEquals(selection, R2Option) ? LauncherConnectionSource.R2 : current.ManualSource;
        var manualSiteSource = SiteSourceSelector.IsEnabled && SiteSourceSelector.SelectedItem is ComboBoxItem { Tag: LauncherSiteSource siteSource }
            ? siteSource
            : current.ManualSiteSource;
        var candidate = current with
        {
            ManualSource = manualSource,
            AutomaticSource = selection is null ? current.AutomaticSource : ReferenceEquals(selection, AutomaticOption),
            ManualSiteSource = manualSiteSource,
            AutomaticSiteSource = SiteAutomaticToggle.IsOn,
            ProxyMode = mode,
            ProxyProtocol = protocol,
            ProxyDownloads = DownloadToggle.IsOn,
            ProxyWebsite = WebsiteToggle.IsOn
        };
        if (mode == LauncherProxyMode.Custom)
        {
            if (LauncherConnectionSettings.TryNormalizeHost(HostBox.Text, out var host) &&
                LauncherConnectionSettings.TryParsePort(PortBox.Text, out var port))
            {
                candidate = candidate with { ProxyHost = host, ProxyPort = port };
                InvalidAddress.Visibility = Visibility.Collapsed;
            }
            else
            {
                candidate = candidate with { ProxyHost = current.ProxyHost, ProxyPort = current.ProxyPort };
                ShowInvalidAddress();
            }
        }
        else
        {
            InvalidAddress.Visibility = Visibility.Collapsed;
        }

        bool changed = candidate != current;
        bool probeTransportChanged = !HasSameProbeTransport(candidate, current);
        bool siteProbeTransportChanged = !HasSameSiteProbeTransport(candidate, current);
        bool hasProbeResults = LauncherConnectionRuntime.HasProbeResults;
        var previousProbeResults = LauncherConnectionRuntime.LastProbeResults;
        bool saved;
        if (changed)
        {
            if (probeTransportChanged)
            {
                _probeCancellation?.Cancel();
                _probeFailed = false;
            }
            if (siteProbeTransportChanged || probeTransportChanged || candidate.AutomaticSiteSource != current.AutomaticSiteSource ||
                candidate.ManualSiteSource != current.ManualSiteSource)
            {
                _catalogStatusKeys = null;
                _siteProbeCancellation?.Cancel();
                _siteProbeFailed = false;
            }
            saved = LauncherConnectionRuntime.Apply(candidate);
            if (!probeTransportChanged && hasProbeResults)
                LauncherConnectionRuntime.PublishProbeResults(candidate, previousProbeResults);
        }
        else
        {
            saved = LauncherConnectionFile.Save(current);
        }
        _settings = LauncherConnectionRuntime.Settings;
        if (!saved)
        {
            SetSaveStatus(Text("saveError"));
        }
        else
        {
            SetSaveStatus(string.Empty);
        }
        UpdateCustomPanel(animated: true);
        RefreshSiteSourceOptions();
        RefreshSourceOptions();
        UpdateProxyRouteSummary();
        UpdateSiteTestStatus();
        UpdateTestStatus();
    }

    private string UiTextOr(string key, string zh, string hant, string en, string ja)
    {
        if (_text is not null)
        {
            string value = _text.Get(key);
            if (!string.Equals(value, key, StringComparison.Ordinal))
                return value;
        }
        return (_text?.Language ?? "zh-CN") switch
        {
            "zh-Hant" => hant,
            "en" => en,
            "ja" => ja,
            _ => zh,
        };
    }

    internal void RefreshUpdateSourceSummary()
    {
        if (UpdateSourceTitle is null || UpdateSourceSummary is null || OpenUpdateSourcesButton is null)
            return;
        UpdateSourceTitle.Text = UiTextOr("connectionUpdateSourceTitle",
            "启动器更新源（8 源测速）", "啟動器更新來源（8 源測速）",
            "Launcher update sources (8 mirrors)", "ランチャー更新ソース（8 ミラー測速）");
        string buttonLabel = UiTextOr("connectionOpenUpdateSources",
            "配置更新源", "設定更新來源", "Configure sources", "更新ソースを設定");
        OpenUpdateSourcesButton.Content = buttonLabel;
        AutomationProperties.SetName(OpenUpdateSourcesButton, buttonLabel);

        if (_windowSettings is null) return;
        var updates = _windowSettings.Current.Updates;
        if (updates.AutoProbeSource)
        {
            UpdateSourceSummary.Text = UiTextOr("connectionUpdateSourceAutoSummary",
                "当前模式：智能并发测速（从 8 个官方/镜像源自动选择最快源）。",
                "目前模式：智慧併發測速（從 8 個官方/鏡像源自動選擇最快來源）。",
                "Current mode: automatic probe (picks the fastest of 8 official/mirror sources).",
                "現在のモード：自動測速（8 つの公式・ミラーから最速を自動選択）。");
        }
        else
        {
            string preferred = string.IsNullOrWhiteSpace(updates.PreferredSource)
                ? Engine.UpdateSettings.SourceLabels[0]
                : updates.PreferredSource;
            if (string.Equals(preferred, "IP", StringComparison.OrdinalIgnoreCase))
                preferred = UiTextOr("updateSourceIpDirect", "IP直连", "IP直連", "Direct IP", "IP直接接続");
            UpdateSourceSummary.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                UiTextOr("connectionUpdateSourceFixedSummary",
                    "当前模式：固定首选 {0}（不可用时自动回退其他源）。",
                    "目前模式：固定首選 {0}（無法使用時自動回退其他來源）。",
                    "Current mode: pinned to {0} (falls back automatically if unreachable).",
                    "現在のモード：{0} に固定（接続不可時は自動でフォールバック）。"),
                preferred);
        }
    }

    internal FrameworkElement SearchTarget(FrameworkElement target) =>
        ProxyScopePanel.Visibility == Visibility.Collapsed && (target == DownloadToggle || target == WebsiteToggle)
            ? DirectRadio : target;

    private void UpdateProxyRouteSummary()
    {
        if (ProxyRouteSummaryTitle is null || ProxyRouteSummaryText is null)
            return;
        ProxyRouteSummaryTitle.Text = UiTextOr("connectionProxyRouteSummaryTitle",
            "当前生效路线摘要", "目前生效路線摘要", "Active routing summary", "現在の通信ルート概要");
        bool proxyActive = _settings.ProxyMode != LauncherProxyMode.Disabled;
        string viaProxy = UiTextOr("connectionRouteViaProxy", "走代理", "經由 Proxy", "Proxy", "プロキシ経由");
        string direct = UiTextOr("connectionRouteDirect", "直连", "直連", "Direct", "直接接続");
        string alwaysDirect = UiTextOr("connectionRouteAlwaysDirect", "始终直连", "一律直連", "Always direct", "常に直接接続");

        string siteRoute = proxyActive && _settings.ProxyWebsite ? viaProxy : direct;
        string downloadRoute = proxyActive && _settings.ProxyDownloads ? viaProxy : direct;
        ProxyRouteSummaryText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
            UiTextOr("connectionProxyRouteSummaryFormat",
                "官网/账号/AI：{0} · R2/工坊/主题：{1} · CC 仓库：{2} · 启动器更新：{1}",
                "官網/帳號/AI：{0} · R2/工作坊/主題：{1} · CC 儲存庫：{2} · 啟動器更新：{1}",
                "Website/Account/AI: {0} · R2/Workshop/Themes: {1} · CC repo: {2} · Launcher updates: {1}",
                "公式サイト/アカウント/AI：{0} · R2/ワークショップ/テーマ：{1} · CC リポジトリ：{2} · ランチャー更新：{1}"),
            siteRoute, downloadRoute, alwaysDirect);
    }

    private void OpenUpdateSources_Click(object sender, RoutedEventArgs args) =>
        OpenUpdateSourcesRequested?.Invoke(this, EventArgs.Empty);

    private void SetSaveStatus(string value)
    {
        SaveStatus.Text = value;
        SaveStatus.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
    }

    private string Text(string key) => LauncherConnectionText.Get(_text?.Language ?? "zh-CN", key);

    private static bool HasSameProbeTransport(LauncherConnectionSettings left, LauncherConnectionSettings right) =>
        left.ProxyMode == right.ProxyMode && left.ProxyProtocol == right.ProxyProtocol &&
        left.ProxyHost == right.ProxyHost && left.ProxyPort == right.ProxyPort &&
        left.ProxyDownloads == right.ProxyDownloads;

    private static bool HasSameSiteProbeTransport(LauncherConnectionSettings left, LauncherConnectionSettings right) =>
        left.ProxyMode == right.ProxyMode && left.ProxyProtocol == right.ProxyProtocol &&
        left.ProxyHost == right.ProxyHost && left.ProxyPort == right.ProxyPort &&
        left.ProxyWebsite == right.ProxyWebsite;

    private void SiteSource_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || SiteSourceSelector.SelectedItem is not ComboBoxItem { Tag: LauncherSiteSource })
            return;
        TrySaveFromControls();
    }

    private void SiteAutomatic_Toggled(object sender, RoutedEventArgs args) => TrySaveFromControls();
    private void SiteLatency_Click(object sender, RoutedEventArgs args) => StartSiteLatencyProbe(checkCatalogs: true);

    private void StartSiteLatencyProbe(bool checkCatalogs = false)
    {
        var network = LauncherOnlineStatus.NetworkToken;
        if (_siteProbeCancellation is not null || network.IsCancellationRequested)
            return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(network);
        var measuredSettings = _settings;
        _catalogStatusKeys = null;
        _siteProbeCancellation = cancellation;
        _siteProbeFailed = false;
        SiteLatencyButton.IsEnabled = false;
        UpdateSiteTestStatus();
        _siteProbeTask = RunSiteLatencyProbeAsync(cancellation, measuredSettings, checkCatalogs);
    }

    // User-initiated only. Exercise the actual clients, without accepting a local snapshot as a live response.
    private static async Task<string> CheckCatalogAsync(Func<CancellationToken, Task> fetch, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await fetch(deadline.Token).ConfigureAwait(false);
            return "catalogReachable";
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return "testTimeout";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return "testUnavailable";
        }
    }

    private static async Task<string> CheckThemeCatalogAsync(CancellationToken token)
    {
        bool partial = false;
        var status = await CheckCatalogAsync(async ct =>
        {
            var client = new LauncherThemeCatalogClient(Engine.LauncherHttpAccess.Client);
            partial = (await client.FetchCombinedAsync(ct).ConfigureAwait(false)).Partial;
        }, token).ConfigureAwait(false);
        return partial ? "catalogPartial" : status;
    }

    private async Task RunSiteLatencyProbeAsync(CancellationTokenSource cancellation, LauncherConnectionSettings measuredSettings, bool checkCatalogs)
    {
        try
        {
            var results = await LauncherSiteRoutes.ProbeAsync(measuredSettings, cancellation.Token);
            var currentSettings = LauncherConnectionRuntime.Settings;
            if (cancellation.IsCancellationRequested || !HasSameSiteProbeTransport(currentSettings, measuredSettings))
                return;
            LauncherConnectionRuntime.PublishSiteProbeResults(currentSettings, results);
            RefreshSiteSourceOptions();
            if (!checkCatalogs) return;
            var token = cancellation.Token;
            var statuses = await Task.WhenAll(
                CheckCatalogAsync(ct => new Engine.RepositoryDownloader(Engine.LauncherHttpAccess.Client)
                    .FetchCatalogAsync(ct, allowOffline: false), token),
                CheckCatalogAsync(LauncherWorkshopClient.FetchExtensionsAsync, token),
                CheckThemeCatalogAsync(token));
            if (token.IsCancellationRequested) return;
            _catalogStatusKeys = statuses;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested && HasSameSiteProbeTransport(LauncherConnectionRuntime.Settings, measuredSettings))
            {
                _siteProbeFailed = true;
                RefreshSiteSourceOptions();
            }
        }
        finally
        {
            if (ReferenceEquals(_siteProbeCancellation, cancellation))
            {
                _siteProbeCancellation = null;
                _siteProbeTask = Task.CompletedTask;
                SiteLatencyButton.IsEnabled = true;
                UpdateSiteTestStatus();
            }
            cancellation.Dispose();
        }
    }

    private void Source_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || SourceSelector.SelectedItem is null)
            return;
        TrySaveFromControls();
    }

    private void ProxyMode_Checked(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        TrySaveFromControls();
    }
    private void Protocol_Changed(object sender, SelectionChangedEventArgs args) => TrySaveFromControls();
    private void Address_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (_loading || _settings.ProxyMode != LauncherProxyMode.Custom)
            return;
        if (LauncherConnectionSettings.TryNormalizeHost(HostBox.Text, out _) &&
            LauncherConnectionSettings.TryParsePort(PortBox.Text, out _))
        {
            InvalidAddress.Visibility = Visibility.Collapsed;
            TrySaveFromControls();
        }
        else
            ShowInvalidAddress();
    }
    private void Address_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_settings.ProxyMode == LauncherProxyMode.Custom &&
            (!LauncherConnectionSettings.TryNormalizeHost(HostBox.Text, out _) || !LauncherConnectionSettings.TryParsePort(PortBox.Text, out _)))
        {
            ShowInvalidAddress();
        }
    }
    private void Download_Toggled(object sender, RoutedEventArgs args) => TrySaveFromControls();
    private void Website_Toggled(object sender, RoutedEventArgs args) => TrySaveFromControls();

    private void Latency_Click(object sender, RoutedEventArgs args) => StartLatencyProbe();

    private void StartLatencyProbe()
    {
        var network = LauncherOnlineStatus.NetworkToken;
        if (_probeCancellation is not null || network.IsCancellationRequested)
            return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(network);
        var measuredSettings = _settings;
        _probeCancellation = cancellation;
        _probeFailed = false;
        LatencyButton.IsEnabled = false;
        UpdateTestStatus();
        _probeTask = RunLatencyProbeAsync(cancellation, measuredSettings);
    }

    private async Task RunLatencyProbeAsync(CancellationTokenSource cancellation, LauncherConnectionSettings measuredSettings)
    {
        try
        {
            var results = await LauncherConnectionRoutes.ProbeAsync(measuredSettings, cancellation.Token);
            var currentSettings = LauncherConnectionRuntime.Settings;
            if (cancellation.IsCancellationRequested || !HasSameProbeTransport(currentSettings, measuredSettings))
                return;
            LauncherConnectionRuntime.PublishProbeResults(currentSettings, results);
            RefreshSourceOptions();
            UpdateTestStatus();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested && HasSameProbeTransport(LauncherConnectionRuntime.Settings, measuredSettings))
            {
                _probeFailed = true;
                RefreshSourceOptions();
            }
        }
        finally
        {
            if (ReferenceEquals(_probeCancellation, cancellation))
            {
                _probeCancellation = null;
                _probeTask = Task.CompletedTask;
                LatencyButton.IsEnabled = true;
                UpdateTestStatus();
            }
            cancellation.Dispose();
        }
    }

    private void ShowInvalidAddress()
    {
        InvalidAddress.Text = Text("proxyInvalid");
        InvalidAddress.Visibility = Visibility.Visible;
    }

    private static void AddEntrance(Storyboard storyboard, DependencyObject target, string property,
        double from, double to, int delay, int duration)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            BeginTime = TimeSpan.FromMilliseconds(delay),
            Duration = TimeSpan.FromMilliseconds(duration),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
    }
}
