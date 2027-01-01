using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _greetingProfileHasIdentity;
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
        _modules.Account.OnClose("GreetingProfile", () => xamlRoot.Changed -= RasterizationChanged);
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
        if (MpVisible && !_multiplayer.Working) PaintMultiplayer();
        else if (MpVisible) UpdateLobbyProfile();
        GreetingSignedOutText.Text = _text.Get(_signIn.Restoring ? "greetingRestoring" : "greetingSignedOut");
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


#if DEBUG
    private void PublishStatusFixture(bool recovered)
    {
        bool limited = Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE") == "limited";
        var results = LauncherSiteRoutes.All.ToDictionary(route => route.Source, route =>
            recovered || (limited && route.Source == LauncherSiteSource.IpDirect)
                ? new LauncherProbeResult(LauncherProbeState.Reachable, 25)
                : new LauncherProbeResult(LauncherProbeState.TimedOut));
        _network.PublishFixture(results);
        if (!limited && !recovered)
            _network.PublishFixture(
                new Dictionary<LauncherSiteSource, LauncherProbeResult>(results));
        ShowGreetingPresence(limited || recovered ? 539 : null);
    }
#endif

    private Task RefreshGreetingPresenceAsync(bool alreadyProbed = false) =>
        _closed ? Task.CompletedTask : _presence.RunAsync(_network, _modules.Connection, alreadyProbed,
            () => _ = _modules.Account.RunAsync("RefreshRankStyles", RefreshRankStylesAsync),
            count => { if (!_closed) ShowGreetingPresence(count); });

    private void ShowGreetingPresence(int? online, bool loading = false)
    {
        if (_network.Current.Mode == OnlineMode.Offline)
        {
            online = null;
            loading = false;
        }
        _lastGreetingPresence = (online, loading);
        string? formatted = online?.ToString("N0", CultureInfo.CurrentCulture);
        var description = formatted is null ? _text.Get(loading ? "greetingOnlineLoading" : "greetingOnlineUnavailable")
            : string.Format(CultureInfo.CurrentCulture, _text.Get("greetingOnlineDescription"), formatted);
        GreetingPresenceText.Text = formatted ?? (loading ? "…" : _text.Get("greetingPresenceOffline"));
        UpdatePresenceDot(_network.Current.Mode);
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

}
