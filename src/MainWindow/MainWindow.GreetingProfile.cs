using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // One random ID per launcher run; neither the account nor the machine identifies this session.
    private readonly Guid _greetingTrafficPageId = Guid.NewGuid();
    private bool _greetingProfileHasIdentity;
    private bool _greetingPresenceInFlight;
    private (int? Online, bool Loading) _lastGreetingPresence;
    private Storyboard? _greetingProfileTransition;

    private void AvatarSampling_Loaded(object sender, RoutedEventArgs args)
    {
        if (Root.XamlRoot is not { } xamlRoot)
            return;

        Root.Loaded -= AvatarSampling_Loaded;
        void RasterizationChanged(XamlRoot root, XamlRootChangedEventArgs change) => RequestAccountAvatarResample();
        xamlRoot.Changed += RasterizationChanged;
        ScaledContent.SizeChanged += (_, _) => RequestAccountAvatarResample();
        Closed += (_, _) => xamlRoot.Changed -= RasterizationChanged;
        RequestAccountAvatarResample();
    }

    private void UpdateGreetingProfile(string? nickname, long? uid)
    {
        bool hasIdentity = nickname is not null && uid is > 0;
        GreetingAvatar.VerticalAlignment = VerticalAlignment.Center;
        GreetingAvatar.ProfilePicture = hasIdentity ? _greetingAvatarSource : null;
        GreetingAvatar.DisplayName = hasIdentity ? nickname! : string.Empty;
        GreetingAvatar.Initials = hasIdentity ? StringInfo.GetNextTextElement(nickname!) : string.Empty;
        UpdateSkinPortrait();
        GreetingSignedOutText.Text = _text.Get(_restoringAccount ? "greetingRestoring" : "greetingSignedOut");
        GreetingSignedOutText.Visibility = hasIdentity ? Visibility.Collapsed : Visibility.Visible;
        GreetingIdentity.Visibility = hasIdentity ? Visibility.Visible : Visibility.Collapsed;
        UpdateAccountIdentityDescription(hasIdentity ? nickname : null);

        if (_greetingProfileHasIdentity == hasIdentity)
            return;

        _greetingProfileHasIdentity = hasIdentity;
        if (GreetingProfileRow.IsLoaded && !OnLaunchPage)
            UpdateLayoutWidth(ScaledContent.Width);
        if (_reduceMotion || !GreetingProfileRow.IsLoaded)
            return;

        // Fade in the replacement content without retaining the old account details or moving the online count.
        _greetingProfileTransition?.Stop();
        ProfilePortrait.Opacity = 1;
        FrameworkElement status = hasIdentity ? GreetingIdentity : GreetingSignedOutText;
        status.Opacity = 1;
        var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
        foreach (var target in new FrameworkElement[] { ProfilePortrait, status })
        {
            var fade = new DoubleAnimation
            {
                From = 0.45, To = 1,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(fade, target);
            Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);
        }
        storyboard.Completed += (_, _) =>
        {
            if (ReferenceEquals(_greetingProfileTransition, storyboard))
                _greetingProfileTransition = null;
            ProfilePortrait.Opacity = 1;
            status.Opacity = 1;
            storyboard.Stop();
        };
        _greetingProfileTransition = storyboard;
        storyboard.Begin();
    }

    private Uri? _preferredTrafficOrigin;

#if DEBUG
    private void PublishStatusFixture(bool recovered)
    {
        bool limited = Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE") == "limited";
        var results = LauncherSiteRoutes.All.ToDictionary(route => route.Source, route =>
            recovered || (limited && route.Source == LauncherSiteSource.IpDirect)
                ? new LauncherProbeResult(LauncherProbeState.Reachable, 25)
                : new LauncherProbeResult(LauncherProbeState.TimedOut));
        LauncherConnectionRuntime.PublishSiteProbeResults(LauncherConnectionRuntime.Settings, results);
        if (!limited && !recovered)
            LauncherConnectionRuntime.PublishSiteProbeResults(LauncherConnectionRuntime.Settings,
                new Dictionary<LauncherSiteSource, LauncherProbeResult>(results));
        ShowGreetingPresence(limited || recovered ? 539 : null);
    }
#endif

    private async Task RefreshOnlineStatusAsync()
    {
        if (_closed || LauncherOnlineStatus.ManualOffline) return;
#if DEBUG
        if (LauncherSingleInstance.NotificationProbe &&
            Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE") is "offline" or "limited")
        {
            PublishStatusFixture(recovered: true);
            return;
        }
#endif
        await LauncherConnectionRuntime.RecheckSiteRoutesAsync(_lifetime.Token, force: true);
        if (_closed || LauncherOnlineStatus.Current.Mode == OnlineMode.Offline) return;
        // Never replay a download, message or AI prompt just to test connectivity.
        RefreshAccountPreferences(force: true);
        await RefreshGreetingPresenceAsync(alreadyProbed: true);
    }

    private async Task RefreshGreetingPresenceAsync(bool alreadyProbed = false)
    {
        if (_closed || _greetingPresenceInFlight || LauncherOnlineStatus.Current.Mode == OnlineMode.Offline) return;
        _ = RefreshRankStylesAsync();
        var network = LauncherOnlineStatus.NetworkToken;
        _greetingPresenceInFlight = true;
        try
        {
            var probeAtStart = LauncherConnectionRuntime.LastSiteProbeResults;
            if (!alreadyProbed)
                LauncherConnectionRuntime.EnsureStartupSiteProbe();
            Uri primary = LauncherData.ServiceOrigin("LAUNCHER_TRAFFIC_ORIGIN", "https://vi.ramirinko.top");
            var candidates = LauncherSiteRoutes.OrderedSiteOrigins(primary).ToList();
            if (_preferredTrafficOrigin is { } preferred && !LauncherConnectionRuntime.HasSiteProbeResults)
            {
                int idx = candidates.FindIndex(u => string.Equals(u.Host, preferred.Host, StringComparison.OrdinalIgnoreCase));
                if (idx > 0)
                {
                    candidates.RemoveAt(idx);
                    candidates.Insert(0, preferred);
                }
            }

            foreach (Uri origin in candidates)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, network);
                    timeout.CancelAfter(TimeSpan.FromSeconds(6));
                    using var heartbeat = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/traffic"))
                    {
                        // Reuse the site's existing heartbeat-only contract. The server's
                        // page-ID retry window deduplicates this process without a cookie.
                        Content = JsonContent.Create(new { pageId = _greetingTrafficPageId, visit = false }, options: LauncherData.Json),
                    };
                    heartbeat.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
                    heartbeat.Headers.TryAddWithoutValidation("X-Launcher-Version", LauncherBuildInfo.DisplayVersion);
                    byte[] payload;
                    try
                    {
                        // The public proxy allowlist rejects all request bodies. Keep this anonymous
                        // heartbeat on the existing direct, cookie-free client instead.
                        payload = await LauncherData.RequestAsync(heartbeat, 2048, timeout.Token);
                    }
                    catch (HttpRequestException error) when (error.StatusCode is not null && !timeout.IsCancellationRequested)
                    {
                        // The public count can still be available if this network rejects POST.
                        payload = await LauncherData.GetPublicAsync(new Uri(origin, "/api/traffic?scope=combined"), 2048, timeout.Token);
                    }
                    var sample = JsonSerializer.Deserialize<LauncherTraffic>(payload, LauncherData.Json);
                    if (sample?.Online is >= 0)
                    {
                        if (network.IsCancellationRequested) return;
                        LauncherOnlineStatus.Success(OnlineFeature.Presence, network);
                        _preferredTrafficOrigin = origin;
                        if (!_closed) ShowGreetingPresence(sample.Online);
                        return;
                    }
                }
                catch (Exception) when (_lifetime.IsCancellationRequested || network.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or
                    InvalidOperationException or OperationCanceledException)
                {
                    // Try fallback mirror origin when primary is unreachable or times out.
                }
            }
            if (!_closed && !network.IsCancellationRequested)
            {
                LauncherOnlineStatus.Failure(OnlineFeature.Presence, network);
                ShowGreetingPresence(null);
                // A failed heartbeat alone cannot distinguish a site error from a lost route.
                // Recheck once after all candidates failed, unless a newer round already finished.
                if (!alreadyProbed && LauncherOnlineStatus.Current.Mode == OnlineMode.Normal &&
                    LauncherSiteRoutes.IsOfficialSiteHost(primary.Host) &&
                    ReferenceEquals(probeAtStart, LauncherConnectionRuntime.LastSiteProbeResults))
                    await LauncherConnectionRuntime.RecheckSiteRoutesAsync(_lifetime.Token, force: true);
            }
        }
        finally { _greetingPresenceInFlight = false; }
    }

    private void ShowGreetingPresence(int? online, bool loading = false)
    {
        if (LauncherOnlineStatus.Current.Mode == OnlineMode.Offline)
        {
            online = null;
            loading = false;
        }
        _lastGreetingPresence = (online, loading);
        string? formatted = online?.ToString("N0", CultureInfo.CurrentCulture);
        var description = formatted is null ? _text.Get(loading ? "greetingOnlineLoading" : "greetingOnlineUnavailable")
            : string.Format(CultureInfo.CurrentCulture, _text.Get("greetingOnlineDescription"), formatted);
        GreetingPresenceText.Text = formatted ?? (loading ? "…" : _text.Get("greetingPresenceOffline"));
        UpdatePresenceDot(LauncherOnlineStatus.Current.Mode);
        GreetingPresenceText.Foreground = _profileInk ?? (Brush)Root.Resources[online.HasValue ? "GreetingOnlineBrush" : "MutedBrush"];
        AutomationProperties.SetName(GreetingPresenceText, description);
        ToolTipService.SetToolTip(GreetingPresenceRow, description);
    }

    private void UpdatePresenceDot(OnlineMode mode)
    {
        bool green = mode == OnlineMode.Normal && _lastGreetingPresence.Online.HasValue;
        if (green == (PresenceGreen.Visibility == Visibility.Visible)) return;
        PresenceGreen.Visibility = green ? Visibility.Visible : Visibility.Collapsed;
        PresenceYellow.Visibility = green ? Visibility.Collapsed : Visibility.Visible;
        if (PresenceDot.IsLoaded && !_reduceMotion && !_highContrast && _appearance.MotionEffects == AppearanceMotionEffects.Full)
            AnimateEntrance(PresenceDot, TimeSpan.Zero, .45);
    }

    private sealed record LauncherTraffic(int? Online);
}
