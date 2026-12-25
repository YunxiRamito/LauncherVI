using System.Globalization;
using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class PluginsPane
{
    private static string[]? ReadCapabilities(string? json, string id, bool requireDeclaration = false)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            int declarations = doc.RootElement.EnumerateObject().Count(p =>
                p.Name.Equals("capabilities", StringComparison.OrdinalIgnoreCase));
            if (declarations > 1 || (requireDeclaration && declarations == 0)) return null;
            var manifest = doc.RootElement.Deserialize<PluginManifest>(PluginJson.Options);
            if (manifest is null || !id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase) ||
                !manifest.IsLoadable(out _) || manifest.Capabilities is null ||
                manifest.Capabilities.Any(string.IsNullOrWhiteSpace)) return null;
            return manifest.Capabilities.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (JsonException) { return null; }
    }

    internal static string[]? InstalledCapabilities(string id)
    {
        try
        {
            if (!LauncherPaths.TryResolveFileInside(LauncherPluginHost.UserPluginRoot(),
                    Path.Combine(id, PluginContract.ManifestFileName), out var file)) return null;
            return ReadCapabilities(File.ReadAllText(file), id, requireDeclaration: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static StackPanel VersionChangeContent(LauncherDialogTheme theme, Func<string, string> text,
        string title, string[]? installed, IReadOnlyList<string> target, string? changelog = null)
    {
        var panel = new StackPanel { Spacing = 10 };
        // ContentDialog owns the show/hide animation and scrolling for this visual tree.
        bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        void Line(string value, string id, bool emphasis = false, bool muted = false)
        {
            var label = new TextBlock
            {
                Text = value, TextWrapping = TextWrapping.Wrap,
                FontSize = muted ? 12 : 14, IsTextSelectionEnabled = true,
            };
            if (!highContrast)
                label.Foreground = new SolidColorBrush(emphasis ? theme.Accent : muted ? theme.Muted : theme.Text);
            if (emphasis) label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            AutomationProperties.SetAutomationId(label, id);
            panel.Children.Add(label);
        }
        void Group(string key, IEnumerable<string> values, bool highlight = false)
        {
            string list = string.Join(", ", values);
            if (list.Length != 0) Line(text(key) + "  " + list, key, highlight, !highlight);
        }
        Line(title, "PluginChangeSummary");
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (installed is null)
        {
            Line(text("workshopPluginUnknownCaps"), "PluginChangeUnknown", emphasis: true);
            if (target.Count != 0)
                Line(string.Join(", ", target), "PluginChangeDeclared");
        }
        else
        {
            Group("workshopPluginNewCaps", target.Except(installed, comparer), highlight: true);
            Group("workshopPluginExistingCaps", target.Intersect(installed, comparer));
            Group("workshopPluginRemovedCaps", installed.Except(target, comparer));
        }
        if (target.Count == 0) Line(text("workshopPluginNoCaps"), "PluginChangeEmpty", muted: true);
        if (!string.IsNullOrWhiteSpace(changelog))
            Line(text("workshopChangelogPrefix") + changelog, "PluginChangeNotes");
        Line(text("workshopPluginRestartHint"), "PluginChangeRestart", muted: true);
        return panel;
    }

    // Invalid entry points produce a faulted LoadedPlugin, but an incompatible contract
    // can be rejected before a row exists. Keep recovery available in that case too.
    private void AddUnloadedRollbackRows(LauncherPluginHost host)
    {
        var seen = host.Plugins.Select(p => p.Manifest.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var record in LauncherWorkshopRegistry.Default().Load())
        {
            if (record.Kind != "plugin" || record.SourceType != "workshop" || record.PluginRollbackHash is null ||
                !seen.Add(record.Id) ||
                LauncherWorkshopStore.GetPluginRollbackVersion(record.Id) is not { Length: > 0 } previous)
                continue;
            string name = string.IsNullOrWhiteSpace(record.DisplayName) ? record.Id : record.DisplayName;
            var body = new StackPanel { Spacing = 6 };
            body.Children.Add(new TextBlock
            {
                Text = $"{name} · {record.Version}", Foreground = _textBrush, TextWrapping = TextWrapping.Wrap,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            });
            var pending = LauncherWorkshopStore.GetPendingPluginOperation(record.Id);
            body.Children.Add(new TextBlock
            {
                Foreground = _mutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Text = _text(pending switch
                {
                    PendingPluginOperation.Remove => "workshopPluginPendingRemove",
                    PendingPluginOperation.Update => "workshopPluginPendingUpdate",
                    PendingPluginOperation.Rollback => "workshopPluginPendingRollback",
                    _ => "pluginsCapLoadFailedBadge",
                }),
            });
            if (pending == PendingPluginOperation.None)
                body.Children.Add(BuildRollbackButton(record.Id, name, record.Version, previous, null, record.Enabled));
            else
                body.Children.Add(BuildRestartActionNotice(_text("workshopPluginRestartHint"), urgent: true));
            var card = new Border { Style = (Style)Resources["PluginCardStyle"], Child = body };
            AutomationProperties.SetAutomationId(card, $"PluginRecovery_{record.Id}");
            if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) LauncherButtonMotion.AttachFade(card);
            LauncherCornerStyle.Sweep(card);
            PluginList.Children.Add(card);
        }
    }

    private Button BuildRollbackButton(string id, string name, string currentVersion, string version,
        LoadedPlugin? plugin, bool? wasEnabled = null)
    {
        var button = RegisterFocusStop(new Button
        {
            Content = $"{_text("workshopPluginRollback")} · {version}", HorizontalAlignment = HorizontalAlignment.Left,
            Background = _softBrush, Foreground = _accentBrush, BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 5, 10, 5), CornerRadius = new CornerRadius(6), IsEnabled = !_busy,
        });
        AutomationProperties.SetAutomationId(button, $"PluginRollback_{id}");
        AutomationProperties.SetName(button, $"{name} · {button.Content}");
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) LauncherButtonMotion.AttachFade(button);
        button.Click += async (_, _) =>
        {
            if (_host is not { } host || _busy || XamlRoot is null) return;
            SoundRequested?.Invoke(this, "selected");
            button.IsEnabled = false;
            try
            {
                string? manifest = LauncherWorkshopStore.GetPluginRollbackManifest(id);
                var target = ReadCapabilities(manifest, id);
                if (target is null)
                {
                    StatusText.Text = _text("workshopPluginRollbackFailed");
                    return;
                }
                string prompt = string.Format(CultureInfo.CurrentCulture, _text("workshopPluginRollbackPrompt"),
                    name, currentVersion, version);
                var content = VersionChangeContent(DialogTheme, _text, prompt, InstalledCapabilities(id), target);
                var dialog = LauncherDialog.Create(XamlRoot, DialogTheme, _text("workshopPluginRollbackTitle"),
                    content, primaryButtonText: _text("workshopPluginRollback"),
                    closeButtonText: _text("cancel"), defaultButton: ContentDialogButton.Close, useNativeTitle: true);
                AutomationProperties.SetAutomationId(dialog, "PluginRollbackConfirm");
                var choice = await LauncherDialog.TryShowSerializedAsync(dialog, "plugins");
                if (choice != ContentDialogResult.Primary)
                {
                    if (choice is null) StatusText.Text = _text("workshopPluginRollbackFailed");
                    else SoundRequested?.Invoke(this, "back");
                    return;
                }
                using var lease = LauncherRuntime.PortOperation.TryEnter();
                var active = host.Plugins.FirstOrDefault(p => p.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (lease is null || !ReferenceEquals(active, plugin) ||
                    LauncherWorkshopStore.GetPluginRollbackVersion(id) != version ||
                    LauncherWorkshopStore.GetPluginRollbackManifest(id) != manifest ||
                    LauncherWorkshopStore.GetPendingPluginOperation(id) != PendingPluginOperation.None)
                {
                    StatusText.Text = _text(lease is null ? "repoAdoptBusy" : "workshopModUpdateChanged");
                    return;
                }
                var result = await RestorePluginAsync(DispatcherQueue, host, id, UiLanguage,
                    host.IsDisabled(id) ? false : wasEnabled);
                StatusText.Text = result.Ok && !result.PendingRestart && !VersionLoaded(host, id, version)
                    ? _text("workshopPluginRollbackFailed") : result.Message;
                Refresh();
                PluginsChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"Rollback failed: {error.Message}");
                StatusText.Text = _text("workshopPluginRollbackFailed");
            }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    // Large backups are copied and verified off the UI thread. The host owns UI objects.
    internal static Task<WorkshopOperationResult> RestorePluginAsync(DispatcherQueue queue, LauncherPluginHost host,
        string id, string language, bool? wasEnabled = null) =>
        Task.Run(() => LauncherWorkshopStore.RollbackPlugin(id, language,
            pluginId => WorkshopPane.InvokeOnUiSync(queue, () => host.PreparePluginReplace(pluginId)),
            (pluginId, enabled) => WorkshopPane.InvokeOnUiSync(queue, () => host.CompletePluginReplace(pluginId, enabled)),
            wasEnabled));

    internal static bool VersionLoaded(LauncherPluginHost host, string id, string version) =>
        host.Plugins.Any(p => !p.IsBuiltIn && p.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase) &&
            p.Error.Length == 0 && (p.Enabled || p.UserDisabled) &&
            !LauncherWorkshopStore.HasPluginUpdate(p.Manifest.Version, version) &&
            !LauncherWorkshopStore.HasPluginUpdate(version, p.Manifest.Version));
}
