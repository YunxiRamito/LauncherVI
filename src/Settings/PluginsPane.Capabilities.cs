using System.Globalization;
using LauncherVI.Plugins;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// Per-plugin consent controls backed by <see cref="LauncherPluginHost"/>.
/// Keeps desktop layout compact: global switches stay at top as hard veto, conditional policy
/// banners are strictly mutually exclusive, write failures distinguish rejection, grant failure,
/// restart-protected revocation, and unprotected revocation, and each plugin card only renders
/// capabilities it explicitly declares.
/// </summary>
public sealed partial class PluginsPane
{
    private static readonly string[] GatedCapabilities =
    [
        PluginCapabilities.ModsLaunch,
        PluginCapabilities.ThemeOverride,
        PluginCapabilities.StorageWrite,
    ];

    private sealed record SaveFailureNotice(
        string PluginName,
        string Capability,
        bool Granted,
        bool RestartProtected,
        PluginCapabilityWriteProtection Protection);

    private SaveFailureNotice? _lastSaveFailure;
    // Value is RestartProtected (true = safety marker persisted, false = unprotected).
    private readonly Dictionary<string, bool> _revokeSaveFailed = new(StringComparer.OrdinalIgnoreCase);

    private static string CapKey(string pluginId, string capability) =>
        $"{pluginId.Trim().ToLowerInvariant()}|{capability.Trim().ToLowerInvariant()}";

    private bool IsGlobalAllowed(string capability) => _host is not null && capability switch
    {
        PluginCapabilities.ModsLaunch => _host.AllowMods,
        PluginCapabilities.ThemeOverride => _host.AllowThemeOverrides,
        PluginCapabilities.StorageWrite => _host.AllowStorage,
        _ => true,
    };

    private string CapabilityShortLabel(string capability) => capability switch
    {
        PluginCapabilities.ModsLaunch => _text("pluginsCapModsShort"),
        PluginCapabilities.ThemeOverride => _text("pluginsCapThemeShort"),
        PluginCapabilities.StorageWrite => _text("pluginsCapStorageShort"),
        _ => capability,
    };

    private string CapabilityDescription(string capability) => capability switch
    {
        PluginCapabilities.ModsLaunch => _text("pluginsCapModsDesc"),
        PluginCapabilities.ThemeOverride => _text("pluginsCapThemeDesc"),
        PluginCapabilities.StorageWrite => _text("pluginsCapStorageDesc"),
        _ => string.Empty,
    };

    private static string CapabilityGlyph(string capability) => capability switch
    {
        PluginCapabilities.ModsLaunch => "\uE7FC",
        PluginCapabilities.ThemeOverride => "\uE790",
        PluginCapabilities.StorageWrite => "\uE8B7",
        _ => "\uE946",
    };

    private string ListSeparator => UiLanguage switch
    {
        "en" => ", ",
        "ja" => "・",
        _ => "、",
    };

    /// <summary>
    /// Renders at most one conditional policy banner in strict priority order:
    /// 1) Live save failure in this session (distinguishing grant failure, protected revoke,
    ///    and unprotected revoke) -> 2) Host last-write unprotected warning -> 3) Safety reset
    /// on load -> 4) First-time upgrade / empty policy consent prompt.
    /// Never shows recovery/error and upgrade banners together.
    /// </summary>
    private void UpdatePolicyBanner(IReadOnlyList<LoadedPlugin> plugins)
    {
        if (PolicyAlertBanner is null)
            return;

        if (_host is null)
        {
            PolicyAlertBanner.Visibility = Visibility.Collapsed;
            return;
        }

        if (_lastSaveFailure is { } failure)
        {
            string capLabel = CapabilityShortLabel(failure.Capability);
            (string titleKey, string bodyKey) = failure.Granted
                ? (failure.RestartProtected
                    ? ("pluginsCapSaveFailedGrantTitle", "pluginsCapSaveFailedGrant")
                    : ("pluginsCapSaveFailedGrantTitle", "pluginsCapSaveFailedGrantUnprotected"))
                : (failure.RestartProtected
                    ? ("pluginsCapRevokeProtectedTitle", "pluginsCapSaveFailedRevoke")
                    : ("pluginsCapRevokeUnprotectedTitle", "pluginsCapSaveFailedRevokeUnprotected"));
            ShowPolicyBanner("\uE7BA", _text(titleKey),
                string.Format(CultureInfo.CurrentCulture, _text(bodyKey), failure.PluginName, capLabel),
                urgent: true);
            return;
        }

        if (_host.LastCapabilityWriteResult is { Saved: false, Protection: PluginCapabilityWriteProtection.Unprotected } lastWrite
            && !lastWrite.RestartProtected)
        {
            ShowPolicyBanner("\uE7BA", _text("pluginsCapWriteUnprotectedFallbackTitle"),
                _text("pluginsCapWriteUnprotectedFallbackBody"),
                urgent: true);
            return;
        }

        if (_host.CapabilityPolicyFailClosedOnLoad)
        {
            ShowPolicyBanner("\uE7BA", _text("pluginsCapFailClosedTitle"), _text("pluginsCapFailClosedBody"),
                urgent: true);
            return;
        }

        if (ShouldShowUpgradeConsentBanner(plugins))
        {
            ShowPolicyBanner("\uE946", _text("pluginsUpgradeConsentTitle"), _text("pluginsUpgradeConsentBody"),
                urgent: false);
            return;
        }

        PolicyAlertBanner.Visibility = Visibility.Collapsed;
    }

    private void ShowPolicyBanner(string glyph, string title, string body, bool urgent)
    {
        PolicyAlertIcon.Glyph = glyph;
        PolicyAlertTitle.Text = title;
        PolicyAlertBody.Text = body;
        PolicyAlertBanner.BorderBrush = urgent ? _accentBrush : _lineBrush;
        PolicyAlertBanner.Visibility = urgent || PolicyBody.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool ShouldShowUpgradeConsentBanner(IReadOnlyList<LoadedPlugin> plugins)
    {
        if (_host is null || plugins.Count == 0)
            return false;

        bool anyUnset = false;
        bool anyUnmigrated = false;
        bool anyExplicitDecision = false;
        bool migratedThisSession = _host.CapabilityPolicyMigratedThisSession;

        foreach (var plugin in plugins)
        {
            if (!plugin.Enabled)
                continue;
            foreach (string capability in GatedCapabilities)
            {
                if (!plugin.Manifest.HasCapability(capability))
                    continue;
                PluginCapabilityStatus status = _host.GetPluginCapabilityStatus(plugin.Manifest.Id, capability);
                if (status.IdentityUnavailable)
                    continue;
                if (!status.PolicyMigrated)
                    anyUnmigrated = true;
                if (status.MigratedThisSession)
                    migratedThisSession = true;
                if (status.Consent == PluginCapabilityConsentState.Unset)
                    anyUnset = true;
                else if (status.Consent is PluginCapabilityConsentState.Granted or PluginCapabilityConsentState.Revoked)
                    anyExplicitDecision = true;
            }
        }

        return anyUnset && (migratedThisSession || anyUnmigrated || !anyExplicitDecision);
    }

    private FrameworkElement? BuildCapabilitiesSection(LoadedPlugin plugin, string displayName)
    {
        if (_host is null)
            return null;

        var manifest = plugin.Manifest;
        var declaredGated = GatedCapabilities.Where(manifest.HasCapability).ToList();
        var networkTargets = manifest.Capabilities
            .Where(entry => entry.StartsWith(PluginCapabilities.NetworkPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry[PluginCapabilities.NetworkPrefix.Length..].Trim())
            .Where(target => target.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var section = new StackPanel { Spacing = 8 };
        section.Children.Add(new Border { Height = 1, Background = _lineBrush });

        if (declaredGated.Count == 0)
        {
            section.Children.Add(new TextBlock
            {
                Text = _text("pluginsCapNoneDeclared"),
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            if (networkTargets.Length > 0)
                section.Children.Add(BuildNetworkFootnote(networkTargets));
            return section;
        }

        PluginCapabilityStatus firstStatus = _host.GetPluginCapabilityStatus(manifest.Id, declaredGated[0]);
        if (firstStatus.IdentityUnavailable)
        {
            section.Children.Add(BuildInlineNotice("\uE7BA", _text("pluginsCapIdentityUnavailable"), urgent: true));
            if (networkTargets.Length > 0)
                section.Children.Add(BuildNetworkFootnote(networkTargets));
            return section;
        }

        if (!plugin.Enabled)
        {
            bool loadFailed = firstStatus.LoadRejected || (!plugin.UserDisabled && plugin.Error.Length > 0);
            string declaredText = string.Join(ListSeparator, declaredGated.Select(CapabilityShortLabel));

            section.Children.Add(BuildCapabilityHeader(
                loadFailed ? _text("pluginsCapLoadFailedBadge") : _text("pluginsCapDisabledBadge"),
                emphasized: loadFailed));
            section.Children.Add(new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture,
                    _text(loadFailed ? "pluginsCapLoadFailedHint" : "pluginsCapDisabledHint"), declaredText),
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            if (networkTargets.Length > 0)
                section.Children.Add(BuildNetworkFootnote(networkTargets));
            return section;
        }

        var entries = declaredGated
            .Select(cap => (Capability: cap,
                            Status: _host.GetPluginCapabilityStatus(manifest.Id, cap),
                            GlobalOn: IsGlobalAllowed(cap)))
            .ToList();

        int grantedCount = entries.Count(item => item.Status.Consent == PluginCapabilityConsentState.Granted);
        int activeCount = entries.Count(item => item.Status.Consent == PluginCapabilityConsentState.Granted && item.GlobalOn);
        bool anyIdentityMismatch = entries.Any(item => item.Status.IdentityMismatch);
        bool anyRevokeUnprotected = entries.Any(item =>
            _revokeSaveFailed.TryGetValue(CapKey(manifest.Id, item.Capability), out bool restartProtected) && !restartProtected);
        bool anyRevokeProtected = entries.Any(item =>
            _revokeSaveFailed.TryGetValue(CapKey(manifest.Id, item.Capability), out bool restartProtected) && restartProtected);

        string badgeText = anyIdentityMismatch
            ? _text("pluginsCapIdentityChangedBadge")
            : grantedCount > activeCount
                ? string.Format(CultureInfo.CurrentCulture, _text("pluginsCapSummarySplitFormat"), grantedCount, activeCount)
                : string.Format(CultureInfo.CurrentCulture, _text("pluginsCapSummaryCountFormat"), activeCount, entries.Count);

        section.Children.Add(BuildCapabilityHeader(badgeText,
            emphasized: anyIdentityMismatch || anyRevokeUnprotected || anyRevokeProtected || activeCount > 0));

        if (anyIdentityMismatch)
            section.Children.Add(BuildInlineNotice("\uE7BA", _text("pluginsCapIdentityChangedBody"), urgent: true));
        else if (anyRevokeUnprotected)
            section.Children.Add(BuildRestartActionNotice(_text("pluginsCapRevokeUnprotectedInline"),
                PluginTextOr("pluginsRestartAfterPermissionFix", "检查权限后重启", "檢查權限後重啟", "Restart launcher", "ランチャーを再起動"),
                urgent: true));
        else if (anyRevokeProtected)
            section.Children.Add(BuildInlineNotice("\uE7BA", _text("pluginsCapRevokeProtectedInline"), urgent: true));

        var list = new StackPanel { Spacing = 6 };
        foreach (var entry in entries)
            list.Children.Add(BuildCapabilityRow(plugin, displayName, entry.Capability, entry.Status, entry.GlobalOn));
        section.Children.Add(list);

        if (networkTargets.Length > 0)
            section.Children.Add(BuildNetworkFootnote(networkTargets));

        return section;
    }

    private FrameworkElement BuildCapabilityHeader(string badgeText, bool emphasized)
    {
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        header.Children.Add(new TextBlock
        {
            Text = _text("pluginsCapSectionTitle"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = _mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var pill = BuildBadgePill(badgeText, emphasized);
        pill.MaxWidth = 188;
        Grid.SetColumn(pill, 1);
        header.Children.Add(pill);
        return header;
    }

    private Border BuildBadgePill(string text, bool emphasized) => new()
    {
        Padding = new Thickness(8, 2, 8, 2),
        CornerRadius = new CornerRadius(10),
        BorderThickness = new Thickness(1),
        BorderBrush = emphasized ? _accentBrush : _lineBrush,
        Background = emphasized ? _softBrush : _cardBrush,
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            Foreground = emphasized ? _accentBrush : _mutedBrush,
        },
    };

    private Border BuildInlineNotice(string glyph, string text, bool urgent)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = _accentBrush,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var copy = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(copy, 1);
        grid.Children.Add(copy);

        return new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = urgent ? _accentBrush : _lineBrush,
            Background = _softBrush,
            Child = grid,
        };
    }

    private FrameworkElement BuildCapabilityRow(LoadedPlugin plugin, string displayName,
        string capability, PluginCapabilityStatus status, bool globalOn)
    {
        string shortLabel = CapabilityShortLabel(capability);
        bool granted = status.Consent == PluginCapabilityConsentState.Granted;

        string stateText = !globalOn
            ? _text("pluginsCapStateGlobalOff")
            : status.Consent switch
            {
                PluginCapabilityConsentState.Granted => _text("pluginsCapStateGranted"),
                PluginCapabilityConsentState.Revoked => _text("pluginsCapStateRevoked"),
                _ => _text("pluginsCapStateDenied"),
            };

        string subtitle = !globalOn
            ? _text(granted ? "pluginsCapStateGlobalOffGrantedHint" : "pluginsCapStateGlobalOffDeniedHint")
            : CapabilityDescription(capability);

        var rowGrid = new Grid { ColumnSpacing = 10 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon
        {
            Glyph = CapabilityGlyph(capability),
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 14,
            Foreground = globalOn && granted ? _accentBrush : _mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rowGrid.Children.Add(icon);

        var meta = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleLine = new Grid { ColumnSpacing = 6, RowSpacing = 2 };
        titleLine.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        titleLine.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        titleLine.RowDefinitions.Add(new() { Height = GridLength.Auto });
        titleLine.RowDefinitions.Add(new() { Height = GridLength.Auto });
        titleLine.Children.Add(new TextBlock
        {
            Text = shortLabel,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var badge = BuildBadgePill(stateText, emphasized: globalOn && granted);
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(badge, 1);
        titleLine.Children.Add(badge);
        titleLine.SizeChanged += (_, args) =>
        {
            bool stack = args.NewSize.Width < 260;
            Grid.SetColumn(badge, stack ? 0 : 1);
            Grid.SetRow(badge, stack ? 1 : 0);
        };
        meta.Children.Add(titleLine);

        if (subtitle.Length > 0)
        {
            meta.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        if (!globalOn)
        {
            string goGlobalLabel = PluginTextOr("pluginsCapGoGlobal",
                "前往开启全局权限", "前往開啟全域權限", "Enable global permission", "グローバル権限を開く");
            var goGlobal = RegisterFocusStop(new Button
            {
                Content = goGlobalLabel,
                MinHeight = 26,
                MinWidth = 0,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 3, 0, 0),
                FontSize = 11,
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(0),
                Background = _softBrush,
                Foreground = _accentBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
            });
            AutomationProperties.SetAutomationId(goGlobal, $"PluginCapGoGlobal_{plugin.Manifest.Id}_{capability}");
            AutomationProperties.SetName(goGlobal, $"{shortLabel} · {goGlobalLabel}");
            goGlobal.Click += (_, _) => RevealGlobalPermissionSwitch(capability);
            meta.Children.Add(goGlobal);
        }
        Grid.SetColumn(meta, 1);
        rowGrid.Children.Add(meta);

        string automationId = $"PluginCap_{plugin.Manifest.Id}_{capability}";
        var capToggle = new ToggleSwitch
        {
            IsOn = granted,
            MinWidth = 0,
            OnContent = string.Empty,
            OffContent = string.Empty,
            IsEnabled = !_busy && globalOn && plugin.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!globalOn)
            capToggle.Opacity = 0.55;
        AutomationProperties.SetAutomationId(capToggle, automationId);
        AutomationProperties.SetName(capToggle,
            string.Format(CultureInfo.CurrentCulture, _text("pluginsCapToggleNameFormat"), displayName, shortLabel));

        string pluginId = plugin.Manifest.Id;
        capToggle.Toggled += (_, _) =>
        {
            if (_syncingPermissions || _busy || _host is null)
                return;
            bool hadFocus = XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), capToggle);
            ApplyPluginCapability(pluginId, displayName, capability, capToggle.IsOn, automationId, hadFocus);
        };

        RegisterFocusStop(capToggle);
        Grid.SetColumn(capToggle, 2);
        rowGrid.Children.Add(capToggle);

        return new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = _lineBrush,
            Background = _cardBrush,
            Opacity = globalOn ? 1.0 : 0.84,
            Child = rowGrid,
        };
    }

    private TextBlock BuildNetworkFootnote(string[] targets) => new()
    {
        Text = string.Format(CultureInfo.CurrentCulture, _text("pluginsCapNetworkDeclaredFormat"),
            string.Join(ListSeparator, targets)),
        FontSize = 11,
        Foreground = _mutedBrush,
        TextWrapping = TextWrapping.Wrap,
    };

    private void ApplyPluginCapability(string pluginId, string displayName, string capability,
        bool granted, string automationId, bool restoreFocus)
    {
        if (_host is null)
            return;

        SoundRequested?.Invoke(this, "toggle");
        PluginCapabilityWriteResult result;
        _busy = true;
        try
        {
            result = _host.SetPluginCapabilityWithResult(pluginId, capability, granted);
        }
        finally
        {
            _busy = false;
        }

        string capLabel = CapabilityShortLabel(capability);
        string key = CapKey(pluginId, capability);

        if (result.Saved)
        {
            _lastSaveFailure = null;
            _revokeSaveFailed.Clear();
            StatusText.Text = granted
                ? string.Format(CultureInfo.CurrentCulture, _text("pluginsCapGrantedReloadHint"), displayName, capLabel)
                : string.Equals(capability, PluginCapabilities.ThemeOverride, StringComparison.OrdinalIgnoreCase)
                    ? string.Format(CultureInfo.CurrentCulture, _text("pluginsCapRevokedThemeStatus"), displayName)
                    : string.Format(CultureInfo.CurrentCulture, _text("pluginsCapRevokedStatus"), displayName, capLabel);
        }
        else if (result.Protection == PluginCapabilityWriteProtection.Rejected)
        {
            // Host refused the change before touching disk (plugin disabled, load-rejected, or undeclared).
            // Never confuse rejection with a disk write failure or revocation protection.
            StatusText.Text = string.Format(CultureInfo.CurrentCulture,
                _text("pluginsCapWriteRejected"), displayName, capLabel);
        }
        else
        {
            bool restartProtected = result.RestartProtected &&
                result.Protection == PluginCapabilityWriteProtection.FailClosedPersisted;
            if (!granted)
                _revokeSaveFailed[key] = restartProtected;

            _lastSaveFailure = new SaveFailureNotice(displayName, capability, granted, restartProtected, result.Protection);
            string bodyKey = granted
                ? (restartProtected ? "pluginsCapSaveFailedGrant" : "pluginsCapSaveFailedGrantUnprotected")
                : (restartProtected ? "pluginsCapSaveFailedRevoke" : "pluginsCapSaveFailedRevokeUnprotected");
            StatusText.Text = string.Format(CultureInfo.CurrentCulture, _text(bodyKey), displayName, capLabel);
        }

        Refresh();
        if (restoreFocus)
            RestoreFocusByAutomationId(automationId);
        PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private string PluginTextOr(string key, string zh, string hant, string en, string ja)
    {
        string value = _text(key);
        if (!string.Equals(value, key, StringComparison.Ordinal))
            return value;
        return UiLanguage switch
        {
            "zh-Hant" => hant,
            "en" => en,
            "ja" => ja,
            _ => zh,
        };
    }

    private bool HasUnprotectedRevokeFailure(string pluginId) =>
        GatedCapabilities.Any(cap =>
            _revokeSaveFailed.TryGetValue(CapKey(pluginId, cap), out bool restartProtected) && !restartProtected);

    private void RevealGlobalPermissionSwitch(string capability)
    {
        SoundRequested?.Invoke(this, "selected");
        if (PolicyBody.Visibility != Visibility.Visible)
        {
            PolicyBody.Visibility = Visibility.Visible;
            PolicyChevron.Glyph = "\uE70E";
            UpdatePolicyBanner(_host?.Plugins.Where(p => !p.IsDanmakuWidget).ToList() ?? []);
        }
        Control target = capability switch
        {
            PluginCapabilities.ModsLaunch => AllowModsToggle,
            PluginCapabilities.ThemeOverride => AllowThemeToggle,
            PluginCapabilities.StorageWrite => AllowStorageToggle,
            _ => PolicyToggle,
        };
        DispatcherQueue?.TryEnqueue(() =>
        {
            PermissionsCard.UpdateLayout();
            PermissionsCard.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = _motion });
            target.Focus(FocusState.Programmatic);
        });
    }

    private Border BuildRestartActionNotice(string message, string? buttonLabel = null, bool urgent = true)
    {
        var stack = new StackPanel { Spacing = 6 };
        var top = new Grid { ColumnSpacing = 8 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.Children.Add(new FontIcon
        {
            Glyph = "\uE7BA",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = _accentBrush,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        });
        var copy = new TextBlock
        {
            Text = message,
            FontSize = 11.5,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(copy, 1);
        top.Children.Add(copy);
        stack.Children.Add(top);

        string restartLabel = buttonLabel ?? PluginTextOr("pluginsRestartNow",
            "立即重启启动器", "立即重新啟動啟動器", "Restart launcher now", "今すぐランチャーを再起動");
        var restartButton = RegisterFocusStop(new Button
        {
            Content = restartLabel,
            MinHeight = 28,
            MinWidth = 0,
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 11.5,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            BorderBrush = _accentBrush,
            Background = _cardBrush,
            Foreground = _accentBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        AutomationProperties.SetName(restartButton, restartLabel);
        restartButton.Click += async (_, _) => await ConfirmAndRestartLauncherAsync();
        stack.Children.Add(restartButton);

        return new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = urgent ? _accentBrush : _lineBrush,
            Background = _softBrush,
            Child = stack,
        };
    }

    private void RestoreFocusByAutomationId(string automationId)
    {
        if (DispatcherQueue is null)
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            var match = _focusStops.FirstOrDefault(control =>
                IsFocusable(control) &&
                string.Equals(AutomationProperties.GetAutomationId(control), automationId, StringComparison.Ordinal));
            match?.Focus(FocusState.Programmatic);
        });
    }
}
