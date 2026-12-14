using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// Converts the assistant's optional, strictly typed action block into user-click-only UI.
/// Marker syntax: [[launcher-actions]]{"actions":[{"type":"page","target":"settings/directories"}]}[[/launcher-actions]]
/// No action is ever dispatched while parsing/rendering.
/// </summary>
public sealed partial class AiChatDrawerPane
{
    private const string AiActionsOpenMarker = "[[launcher-actions]]";
    private const string AiActionsCloseMarker = "[[/launcher-actions]]";
    private const int AiActionsPayloadLimit = 4096;
    private const int AiActionsCountLimit = 4;

    private enum AiSuggestionKind { Page, Folder }
    private sealed record AiSuggestion(AiSuggestionKind Kind, string Target, string LabelKey, string Fallback);

    private static readonly IReadOnlyDictionary<string, (string Path, string LabelKey, string Fallback)> AiKnownFolders =
        new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["data"] = (LauncherPaths.DataDir, "aiActionFolderData", "Launcher 数据目录"),
            ["logs"] = (LauncherPaths.LogDir, "aiActionFolderLogs", "日志目录"),
            ["cache"] = (LauncherPaths.CacheDir, "aiActionFolderCache", "缓存目录"),
            ["downloads"] = (LauncherPaths.DownloadDir, "aiActionFolderDownloads", "下载目录"),
            ["save-backups"] = (LauncherPaths.SaveBackupDir, "aiActionFolderSaveBackups", "存档备份目录"),
            ["ports"] = (LauncherPaths.DefaultPortsDir, "aiActionFolderPorts", "端口目录"),
        };

    /// <summary>
    /// Removes a single constrained action marker from finalized assistant text and renders
    /// validated suggestions into <paramref name="actionPanel"/>. The caller owns the panel's
    /// placement (typically directly below the assistant bubble).
    /// </summary>
    internal string CleanAssistantTextAndRenderActions(string finalizedAssistantText, Panel actionPanel)
    {
        ArgumentNullException.ThrowIfNull(actionPanel);
        string text = finalizedAssistantText ?? string.Empty;
        int markerStart = text.IndexOf(AiActionsOpenMarker, StringComparison.Ordinal);
        if (markerStart < 0)
        {
            actionPanel.Children.Clear();
            return text;
        }

        int payloadStart = markerStart + AiActionsOpenMarker.Length;
        int markerEnd = text.IndexOf(AiActionsCloseMarker, payloadStart, StringComparison.Ordinal);
        string cleaned = markerEnd < 0
            ? text[..markerStart].TrimEnd()
            : (text[..markerStart] + text[(markerEnd + AiActionsCloseMarker.Length)..]).Trim();

        actionPanel.Children.Clear();
        if (markerEnd < 0 || markerEnd - payloadStart is <= 0 or > AiActionsPayloadLimit)
            return cleaned;

        IReadOnlyList<AiSuggestion> suggestions = ParseAiSuggestions(text[payloadStart..markerEnd]);
        if (suggestions.Count == 0)
            return cleaned;

        var row = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        foreach (AiSuggestion suggestion in suggestions)
        {
            var button = new Button
            {
                Content = ResolveActionText(suggestion.LabelKey, suggestion.Fallback),
                MinHeight = 32,
                Padding = new Thickness(12, 5, 12, 5),
                Background = (Microsoft.UI.Xaml.Media.Brush)Resources["AiAccentSoftBrush"],
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["AiOnAccentSoftBrush"],
                Margin = new Thickness(0, 6, 0, 0),
                CornerRadius = ComposerBar.CornerRadius,
                Tag = suggestion
            };
            AutomationProperties.SetName(button, ResolveActionText(suggestion.LabelKey, suggestion.Fallback));
            AutomationProperties.SetAutomationId(button, "AiSuggestedAction_" + suggestion.Kind + "_" + suggestion.Target.Replace('/', '_'));
            button.Click += SuggestedAction_Click;
            row.Children.Add(button);
        }

        actionPanel.Children.Add(row);
        var entrance = new Storyboard();
        var opacity = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(180), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(opacity, row);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        entrance.Children.Add(opacity);
        entrance.Begin();
        return cleaned;
    }

    private static IReadOnlyList<AiSuggestion> ParseAiSuggestions(string payload)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 4, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !HasExactProperties(root, "actions") ||
                !root.TryGetProperty("actions", out JsonElement actions) || actions.ValueKind != JsonValueKind.Array)
                return Array.Empty<AiSuggestion>();

            var result = new List<AiSuggestion>(AiActionsCountLimit);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement action in actions.EnumerateArray())
            {
                if (result.Count == AiActionsCountLimit) break;
                if (action.ValueKind != JsonValueKind.Object || !action.TryGetProperty("type", out JsonElement typeElement) ||
                    typeElement.ValueKind != JsonValueKind.String || !action.TryGetProperty("target", out JsonElement targetElement) ||
                    targetElement.ValueKind != JsonValueKind.String)
                    continue;

                string type = typeElement.GetString() ?? string.Empty;
                string target = targetElement.GetString() ?? string.Empty;
                AiSuggestion? suggestion = null;
                if (string.Equals(type, "page", StringComparison.Ordinal) && HasExactProperties(action, "type", "target") &&
                    LauncherProtocol.TryNormalizePage(target, out string canonical))
                {
                    string pageKey = "aiActionPage_" + canonical.Replace('/', '_');
                    suggestion = new(AiSuggestionKind.Page, canonical, pageKey, GetPageFallback(canonical));
                }
                else if (string.Equals(type, "folder", StringComparison.Ordinal) && HasExactProperties(action, "type", "target") &&
                         AiKnownFolders.TryGetValue(target, out var folder))
                {
                    suggestion = new(AiSuggestionKind.Folder, target.ToLowerInvariant(), folder.LabelKey, folder.Fallback);
                }

                if (suggestion is not null && seen.Add(suggestion.Kind + ":" + suggestion.Target))
                    result.Add(suggestion);
            }
            return result;
        }
        catch (JsonException)
        {
            return Array.Empty<AiSuggestion>();
        }
    }

    private static bool HasExactProperties(JsonElement element, params string[] expected)
    {
        var names = new HashSet<string>(expected, StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
            if (!names.Remove(property.Name)) return false;
        return names.Count == 0;
    }

    private static string GetPageFallback(string canonical) => canonical switch
    {
        "home" => "首页",
        "repositories" => "仓库",
        "repository-picker" => "选择仓库",
        "launch-params" or "settings/launch-params" => "启动参数",
        "mods" or "settings/mods" => "模组",
        "saves" or "settings/saves" => "存档",
        "workshop" or "settings/workshop" => "工坊",
        "plugins" or "settings/plugins" => "插件",
        "diagnostics" => "诊断",
        "settings/directories" => "目录设置",
        "settings" => "设置",
        "settings/account" => "账号设置",
        "settings/appearance" => "外观设置",
        "settings/connection" => "连接设置",
        "settings/repositories" => "仓库设置",
        "settings/shaders" => "着色器设置",
        "settings/updates" => "更新设置",
        "settings/ai" => "AI 设置",
        "settings/widgets" => "小组件设置",
        "settings/about" => "关于",
        _ => canonical
    };

    private string ResolveActionText(string key, string fallback)
    {
        string value = _text(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    private void SuggestedAction_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: AiSuggestion suggestion } || _isClosing || !_isOpen)
            return;

        SoundRequested?.Invoke(this, "selected");
        if (suggestion.Kind == AiSuggestionKind.Page)
        {
            if (!LauncherProtocol.TryNormalizePage(suggestion.Target, out string canonical)) return;
            _orchestrator.LocalProtocolDispatch?.Invoke(new LauncherProtocolRequest(LauncherProtocolActivation.OpenPage, Target: canonical));
            return;
        }

        if (AiKnownFolders.TryGetValue(suggestion.Target, out var folder))
            LauncherPaths.RevealInExplorer(folder.Path);
    }
}
