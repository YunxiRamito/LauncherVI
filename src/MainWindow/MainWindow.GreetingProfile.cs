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
        GreetingAvatar.ProfilePicture = hasIdentity ? _greetingAvatarSource : null;
        GreetingAvatar.DisplayName = hasIdentity ? nickname! : string.Empty;
        GreetingAvatar.Initials = hasIdentity ? StringInfo.GetNextTextElement(nickname!) : string.Empty;
        GreetingUidText.Text = hasIdentity
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("greetingUid"), uid!.Value.ToString(CultureInfo.InvariantCulture))
            : _text.Get("greetingSignedOut");

        if (_greetingProfileHasIdentity == hasIdentity)
            return;

        _greetingProfileHasIdentity = hasIdentity;
        if (_reduceMotion || !GreetingProfileRow.IsLoaded)
            return;

        // Fade in the replacement content without retaining the old account details or moving the online count.
        _greetingProfileTransition?.Stop();
        GreetingAvatar.Opacity = 1;
        GreetingUidText.Opacity = 1;
        var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
        foreach (var target in new FrameworkElement[] { GreetingAvatar, GreetingUidText })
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
            GreetingAvatar.Opacity = 1;
            GreetingUidText.Opacity = 1;
            storyboard.Stop();
        };
        _greetingProfileTransition = storyboard;
        storyboard.Begin();
    }

    private async Task RefreshGreetingPresenceAsync()
    {
        if (_closed || _greetingPresenceInFlight) return;
        _greetingPresenceInFlight = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var origin = LauncherData.ServiceOrigin("LAUNCHER_TRAFFIC_ORIGIN", "https://vi.ramirinko.top");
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
            if (!_closed) ShowGreetingPresence(sample?.Online is >= 0 ? sample.Online : null);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or
            InvalidOperationException or OperationCanceledException)
        {
            if (!_closed) ShowGreetingPresence(null);
        }
        finally { _greetingPresenceInFlight = false; }
    }

    private void ShowGreetingPresence(int? online, bool loading = false)
    {
        string? formatted = online?.ToString("N0", CultureInfo.CurrentCulture);
        var label = formatted is null ? "—" : string.Format(CultureInfo.CurrentCulture, _text.Get("greetingOnlineCount"), formatted);
        var description = formatted is null ? _text.Get(loading ? "greetingOnlineLoading" : "greetingOnlineUnavailable")
            : string.Format(CultureInfo.CurrentCulture, _text.Get("greetingOnlineDescription"), formatted);
        var brush = (Brush)Root.Resources[online.HasValue ? "GreetingOnlineBrush" : "MutedBrush"];
        GreetingPresenceText.Text = label;
        GreetingPresenceDot.Fill = brush;
        AutomationProperties.SetName(GreetingPresenceText, description);
        ToolTipService.SetToolTip(GreetingPresenceRow, description);
    }

    private sealed record LauncherTraffic(int? Online);
}
