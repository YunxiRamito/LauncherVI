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
    private Storyboard? _entranceStoryboard;
    private Storyboard? _proxyStoryboard;
    private bool _loading = true;
    private bool _reduceMotion;
    private bool _startupProbeStarted;
    private bool _customPanelPresented;
    private bool _probeFailed;

    public ConnectionPane()
    {
        InitializeComponent();
        _settings = LauncherConnectionRuntime.Settings;
        _allStops = [SourceSelector, LatencyButton, AutomaticToggle, DirectRadio, SystemRadio, CustomRadio,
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
        RouteTitle.Text = Get("routeTitle");
        RouteHint.Text = Get("routeHint");
        ToolTipService.SetToolTip(LatencyButton, Get("runTest"));
        AutomationProperties.SetName(LatencyButton, Get("runTest"));
        AutoTitle.Text = Get("autoTitle");
        AutomaticToggle.OnContent = Get("on");
        AutomaticToggle.OffContent = Get("off");
        AutomationProperties.SetName(AutomaticToggle, AutoTitle.Text);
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
        DownloadToggle.OnContent = Get("on");
        DownloadToggle.OffContent = Get("off");
        WebsiteTitle.Text = Get("proxyWebsite");
        WebsiteHint.Text = Get("proxyWebsiteHint");
        WebsiteToggle.OnContent = Get("on");
        WebsiteToggle.OffContent = Get("off");
        AutomationProperties.SetName(DownloadToggle, DownloadTitle.Text);
        AutomationProperties.SetName(WebsiteToggle, WebsiteTitle.Text);
        AutomationProperties.SetLabeledBy(SourceSelector, RouteTitle);
        AutomationProperties.SetLabeledBy(ProtocolSelector, ProtocolLabel);
        AutomationProperties.SetLabeledBy(HostBox, HostLabel);
        AutomationProperties.SetLabeledBy(PortBox, PortLabel);
        if (InvalidAddress.Visibility == Visibility.Visible)
            ShowInvalidAddress();
        if (SaveStatus.Visibility == Visibility.Visible)
            SetSaveStatus(Get("saveError"));
        RefreshSourceOptions();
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
        AutomaticToggle.IsOn = _settings.AutomaticSource;
        DirectRadio.IsChecked = _settings.ProxyMode == LauncherProxyMode.Disabled;
        SystemRadio.IsChecked = _settings.ProxyMode == LauncherProxyMode.System;
        CustomRadio.IsChecked = _settings.ProxyMode == LauncherProxyMode.Custom;
        ProtocolSelector.SelectedIndex = (int)_settings.ProxyProtocol;
        HostBox.Text = _settings.ProxyHost;
        PortBox.Text = _settings.ProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        DownloadToggle.IsOn = _settings.ProxyDownloads;
        WebsiteToggle.IsOn = _settings.ProxyWebsite;
        RefreshSourceOptions();
        UpdateCustomPanel(animated: false);
        _loading = false;
        UpdateTestStatus();
    }

    internal void AnimateEntrance(bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
        _entranceStoryboard?.Stop();
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            foreach (Border card in new[] { SourceCard, ProxyCard })
                card.Opacity = 1;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        AddEntrance(storyboard, PaneBody, "Opacity", 0, 1, 0, 240);
        AddEntrance(storyboard, PaneMotion, "Y", 8, 0, 0, 300);
        AddEntrance(storyboard, SourceCard, "Opacity", 0, 1, 35, 210);
        AddEntrance(storyboard, ProxyCard, "Opacity", 0, 1, 80, 210);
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

    internal ComboBox? OpenComboBox => new[] { SourceSelector, ProtocolSelector }.FirstOrDefault(combo => combo.IsDropDownOpen);

    internal Task CancelPendingProbe()
    {
        if (_probeCancellation is null)
            return _probeTask;

        _probeCancellation.Cancel();
        UpdateTestStatus();
        return _probeTask;
    }

    private void Pane_Loaded(object sender, RoutedEventArgs args)
    {
        if (_startupProbeStarted)
            return;
        _startupProbeStarted = true;
        StartLatencyProbe();
    }

    private void Pane_Unloaded(object sender, RoutedEventArgs args) => _ = CancelPendingProbe();

    private void RefreshSourceOptions()
    {
        if (SourceSelector is null)
            return;
        bool wasLoading = _loading;
        _loading = true;
        var decision = LauncherConnectionRuntime.RouteDecision;
        // The selector always shows the route that is actually in effect: the saved manual pick when
        // automatic routing is off, the resolved best route when it is on. Automatic mode locks manual picks.
        var displayed = decision.EffectiveSource;
        var routes = LauncherConnectionRoutes.All;
        bool canUpdateInPlace = SourceSelector.Items.Count == routes.Count;
        if (canUpdateInPlace)
        {
            for (int i = 0; i < routes.Count; i++)
            {
                if (SourceSelector.Items[i] is not ComboBoxItem existing ||
                    existing.Tag is not LauncherConnectionSource tag || tag != routes[i].Source)
                {
                    canUpdateInPlace = false;
                    break;
                }
            }
        }

        ComboBoxItem? selected = null;
        if (canUpdateInPlace)
        {
            // Mutating ComboBox.Items via Clear() during SelectionChanged or while a latency probe
            // finishes with the dropdown open throws WinUI 3 COMException (0x80070490).
            for (int i = 0; i < routes.Count; i++)
            {
                var route = routes[i];
                var item = (ComboBoxItem)SourceSelector.Items[i];
                var status = FormatProbe(route.Source);
                var label = LauncherConnectionRuntime.HasProbeResults || _probeFailed ? $"{route.Label} · {status}" : route.Label;
                if (!Equals(item.Content, label))
                    item.Content = label;
                AutomationProperties.SetName(item, label);
                if (route.Source == displayed)
                    selected = item;
            }
        }
        else
        {
            SourceSelector.Items.Clear();
            foreach (var route in routes)
            {
                var status = FormatProbe(route.Source);
                var label = LauncherConnectionRuntime.HasProbeResults || _probeFailed ? $"{route.Label} · {status}" : route.Label;
                var item = new ComboBoxItem { Content = label, Tag = route.Source };
                AutomationProperties.SetName(item, label);
                SourceSelector.Items.Add(item);
                if (route.Source == displayed)
                    selected = item;
            }
        }
        if (!ReferenceEquals(SourceSelector.SelectedItem, selected))
            SourceSelector.SelectedItem = selected;
        SourceSelector.IsEnabled = !decision.Automatic;
        string hint = decision.Automatic ? Text(decision.Measured ? "autoLockedHint" : "autoFallbackHint") : string.Empty;
        AutoHint.Text = hint;
        AutoHint.Visibility = decision.Automatic ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(SourceSelector, hint);
        _loading = wasLoading;
    }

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
        // Only a selector the user can actually operate writes the saved manual preference. While automatic
        // routing is on the selector is locked and shows the resolved route, so it must not overwrite it.
        var manualSource = SourceSelector.IsEnabled && SourceSelector.SelectedItem is ComboBoxItem { Tag: LauncherConnectionSource source }
            ? source
            : current.ManualSource;
        var candidate = current with
        {
            ManualSource = manualSource,
            AutomaticSource = AutomaticToggle.IsOn,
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
        bool hasProbeResults = LauncherConnectionRuntime.HasProbeResults;
        var previousProbeResults = LauncherConnectionRuntime.LastProbeResults;
        bool saved;
        if (changed)
        {
            if (probeTransportChanged)
            {
                CancelPendingProbe();
                _probeFailed = false;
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
        RefreshSourceOptions();
        UpdateTestStatus();
    }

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

    private void Source_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || SourceSelector.SelectedItem is not ComboBoxItem { Tag: LauncherConnectionSource })
            return;
        TrySaveFromControls();
    }

    private void Automatic_Toggled(object sender, RoutedEventArgs args) => TrySaveFromControls();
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
        if (_probeCancellation is not null)
            return;
        var cancellation = new CancellationTokenSource();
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
