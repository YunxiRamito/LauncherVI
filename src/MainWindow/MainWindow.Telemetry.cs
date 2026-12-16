using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _telemetryDialogOpen;
    private int _starScoutCount = -1;
    private int _scoutEpoch;
    private readonly SemaphoreSlim _scoutSync = new(1, 1);

    private void InitializeTelemetryUi()
    {
        var telemetry = LauncherRuntime.Settings.Telemetry;
        PreferencesPane.SetStarScoutConsent(string.Equals(telemetry.ConsentState, "accepted", StringComparison.OrdinalIgnoreCase));
        PreferencesPane.StarScoutConsentChanged += StarScoutConsentChanged;
        PreferencesPane.StarScoutAdviceRequested += (_, _) =>
        {
            bool accepted = LauncherRuntime.Settings.Telemetry.ConsentState == "accepted";
            string? repo = accepted && SelectedRepository is { Length: > 0 } selected && selected != CustomRepositoryId
                ? ActiveRepositoryCatalog?.Find(selected)?.Repo : null;
            string? gpu = accepted ? LauncherBenchmarkCollector.GetHardwareSpec().Gpu : null;
            SettingsPane.OpenExternalUrl(LauncherTelemetryClient.BuildScoutAdviceUrl(accepted, repo, gpu));
        };
    }

    private async Task InitializeTelemetryConsentAsync()
    {
        if (_closed)
            return;

        // The welcome flow must not depend on a network request or race the old consent dialog.
        if (LauncherRuntime.Settings.WelcomePending)
        {
            _ = StartupStepAsync("scout-count", RefreshStarScoutCountAsync());
            if (!_hasProtocolActivation && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE")))
                await ShowWelcomeAsync();
            return;
        }
        await RefreshStarScoutCountAsync();
        if (_closed)
            return;

        var settings = LauncherRuntime.Settings;
        if (string.Equals(settings.Telemetry.ConsentState, "unset", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE")))
                await ShowTelemetryConsentDialogAsync().ConfigureAwait(true);
            return;
        }

        await SyncStarScoutAsync().ConfigureAwait(true);
    }

    private async Task RefreshStarScoutCountAsync()
    {
        int count = await LauncherTelemetryClient.FetchStarScoutDeviceCountAsync(_lifetime.Token).ConfigureAwait(true);
        if (_closed)
            return;

        if (count >= 0)
        {
            _starScoutCount = count;
            PreferencesPane.SetStarScoutCount(count);
        }
    }

    private StackPanel CreateScoutInformation(LauncherDialogTheme theme, CheckBox? choice = null)
    {
        var bodyStack = new StackPanel { Spacing = 12 };

        // 1. Concise intro line
        bodyStack.Children.Add(new TextBlock
        {
            Text = _text.Get("scoutLead"),
            FontSize = 13,
            Foreground = new SolidColorBrush(theme.Muted),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
        });

        // Keep the opt-in next to the upload notice even when the full details need scrolling.
        if (choice is not null)
            bodyStack.Children.Add(choice);

        // 2. Structured WinUI 3 subtle info card: scope + privacy promise
        var scopeCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(theme.Line),
            Background = new SolidColorBrush(_palette.IsDark
                ? ColorHelper.FromArgb(0x12, 0xFF, 0xFF, 0xFF)
                : ColorHelper.FromArgb(0x0A, 0x00, 0x00, 0x00)),
            Padding = new Thickness(13, 11, 13, 11),
        };
        var scopeStack = new StackPanel { Spacing = 10 };

        scopeStack.Children.Add(MakeTelemetryRow(
            "\uE950", _text.Get("scoutHardware"),
            _text.Get("scoutHardwareDetail"),
            theme.Accent, theme.Text, theme.Muted));

        scopeStack.Children.Add(MakeTelemetryRow(
            "\uE9D9", _text.Get("scoutRun"),
            _text.Get("scoutRunDetail"),
            theme.Accent, theme.Text, theme.Muted));

        scopeStack.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(theme.Line),
            Margin = new Thickness(0, 1, 0, 1),
        });

        var promiseGrid = new Grid { ColumnSpacing = 8 };
        promiseGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        promiseGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var shieldIcon = new FontIcon
        {
            Glyph = "\uEA18",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = new SolidColorBrush(theme.Muted),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        Grid.SetColumn(shieldIcon, 0);
        promiseGrid.Children.Add(shieldIcon);

        var promiseText = new TextBlock
        {
            Text = _text.Get("scoutPrivacy"),
            FontSize = 12,
            Foreground = new SolidColorBrush(theme.Muted),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        };
        Grid.SetColumn(promiseText, 1);
        promiseGrid.Children.Add(promiseText);
        scopeStack.Children.Add(promiseGrid);

        scopeCard.Child = scopeStack;
        bodyStack.Children.Add(scopeCard);

        // 3. Highlighted Star-Scout reward banner with native metallic badge
        var incentiveCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(0x44, theme.Accent.R, theme.Accent.G, theme.Accent.B)),
            Background = new SolidColorBrush(ColorHelper.FromArgb(0x18, theme.Accent.R, theme.Accent.G, theme.Accent.B)),
            Padding = new Thickness(13, 10, 13, 10),
        };
        var incentiveGrid = new Grid { ColumnSpacing = 12 };
        incentiveGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        incentiveGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (CreateRankBadge("star-scout", null, 13) is { } starScoutBadge)
        {
            starScoutBadge.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(starScoutBadge, 0);
            incentiveGrid.Children.Add(starScoutBadge);
        }

        var incentiveTextStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var incentiveTitleRow = new StackPanel { Spacing = 4 };
        incentiveTitleRow.Children.Add(new TextBlock
        {
            Text = _text.Get("scoutBadge"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(theme.Text),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (_starScoutCount >= 0)
        {
            incentiveTitleRow.Children.Add(new TextBlock
            {
                Text = string.Format(_text.Get("scoutDevices"), _starScoutCount),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11.5,
                Foreground = new SolidColorBrush(theme.Muted),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        incentiveTextStack.Children.Add(incentiveTitleRow);
        incentiveTextStack.Children.Add(new TextBlock
        {
            Text = _text.Get("scoutBadgeDetail"),
            FontSize = 12,
            Foreground = new SolidColorBrush(theme.Muted),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
        });
        Grid.SetColumn(incentiveTextStack, 1);
        incentiveGrid.Children.Add(incentiveTextStack);

        incentiveCard.Child = incentiveGrid;
        bodyStack.Children.Add(incentiveCard);
        LauncherCornerStyle.Sweep(bodyStack, theme.Rounded);
        return bodyStack;

        static FrameworkElement MakeTelemetryRow(string glyph, string title, string detail,
            Windows.UI.Color accent, Windows.UI.Color text, Windows.UI.Color muted)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = new FontIcon
            {
                Glyph = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 15,
                Foreground = new SolidColorBrush(accent),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            };
            Grid.SetColumn(icon, 0);
            row.Children.Add(icon);

            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(text),
            });
            stack.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 12,
                Foreground = new SolidColorBrush(muted),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
            });
            Grid.SetColumn(stack, 1);
            row.Children.Add(stack);
            return row;
        }
    }

    private async Task ShowTelemetryConsentDialogAsync()
    {
        if (_closed || _telemetryDialogOpen || _errorDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = LauncherDialog.Create(
            xamlRoot,
            theme,
            _text.Get("scoutTitle"),
            LauncherDialog.Scroll(CreateScoutInformation(theme), maxHeight: 380),
            primaryButtonText: _text.Get("scoutAccept"),
            closeButtonText: _text.Get("scoutDecline"),
            defaultButton: ContentDialogButton.Primary);
        AttachDialogBackSound(dialog);

        _telemetryDialogOpen = true;
        try
        {
            var shown = await LauncherDialog.TryShowSerializedAsync(dialog, "telemetry");
            if (shown is not { } result)
                return;
            bool accepted = result == ContentDialogResult.Primary;
            PreferencesPane.SetStarScoutConsent(accepted);
            await SetStarScoutChoiceAsync(accepted, initialPrompt: true).ConfigureAwait(true);
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write("telemetry", $"隐私授权弹窗未能打开：{error.Message}");
        }
        finally
        {
            _telemetryDialogOpen = false;
        }
    }

    private void StarScoutConsentChanged(object? sender, bool accepted)
    {
        if (!_closed) _ = SetStarScoutChoiceAsync(accepted, initialPrompt: false);
    }

    private Task SetStarScoutChoiceAsync(bool accepted, bool initialPrompt)
    {
        // A run spanning any change of consent is never uploaded, even after quick off/on.
        Interlocked.Increment(ref _scoutEpoch);
        var telemetry = LauncherRuntime.Settings.Telemetry;
        telemetry.ConsentState = accepted ? "accepted" : "declined";
        telemetry.ConsentVersion = 2;
        telemetry.StarScoutHardwareV2Sent = false;
        telemetry.StarScoutSynced = false;
        telemetry.StarScoutSyncUid = _account?.Uid ?? 0;
        // A guest opt-in follows the next sign-in. Declining the first prompt or turning
        // off while signed out must never withdraw a future account's grant.
        telemetry.StarScoutChoicePending = accepted || (!initialPrompt && telemetry.StarScoutSyncUid > 0);
        LauncherRuntime.Save();
        return SyncStarScoutAsync();
    }

    private async Task SyncStarScoutAsync()
    {
        // Serialize login, startup and toggle requests. Re-read the latest desired state
        // after waiting. An obsolete grant response must never overwrite a newer refusal.
        await _scoutSync.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_closed) return;
            int epoch = Volatile.Read(ref _scoutEpoch);
            var telemetry = LauncherRuntime.Settings.Telemetry;
            bool accepted = telemetry.ConsentState == "accepted";
            long uid = _account?.Uid ?? 0;
            string? token = LauncherAccountClient.CurrentAccessToken;
            var action = ScoutConsentPlan.Resolve(accepted, telemetry.StarScoutChoicePending,
                telemetry.StarScoutSynced, telemetry.StarScoutSyncUid, uid);
            if (action != ScoutAccountAction.None && !string.IsNullOrWhiteSpace(token))
            {
                if (action == ScoutAccountAction.Grant && telemetry.StarScoutSyncUid == 0)
                {
                    telemetry.StarScoutSyncUid = uid;
                    LauncherRuntime.Save();
                }
                // Existing installations only reconcile existing grants. Only a new explicit
                // choice may grant access, so an older device cannot restore a revoked badge.
                bool synced = await LauncherTelemetryClient.UpdateStarScoutConsentAsync(
                    accepted, token, syncOnly: action == ScoutAccountAction.Reconcile, _lifetime.Token).ConfigureAwait(true);
                if (_closed || epoch != Volatile.Read(ref _scoutEpoch)) return;
                if (synced)
                {
                    telemetry.StarScoutSynced = accepted;
                    telemetry.StarScoutChoicePending = false;
                    telemetry.StarScoutSyncUid = uid;
                    LauncherRuntime.Save();
                    if (_account?.Uid == uid)
                    {
                        RefreshAccountPreferences(force: true);
                        UpdateAccountDisplay();
                    }
                }
            }

            if (!accepted || telemetry.StarScoutHardwareV2Sent || epoch != Volatile.Read(ref _scoutEpoch)) return;
            var spec = LauncherBenchmarkCollector.GetHardwareSpec() with { ConsentVersion = telemetry.ConsentVersion };
            bool sent = await LauncherTelemetryClient.ReportHardwareAsync(spec, _lifetime.Token).ConfigureAwait(true);
            if (sent && !_closed && epoch == Volatile.Read(ref _scoutEpoch))
            {
                telemetry.StarScoutHardwareV2Sent = true;
                LauncherRuntime.Save();
            }
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"consent sync skipped: {error.GetType().Name}");
        }
        finally
        {
            _scoutSync.Release();
        }
    }
}
