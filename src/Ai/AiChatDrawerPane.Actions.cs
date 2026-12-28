using System.Text.Json;
using LauncherVI.Ai;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace LauncherVI;

/// <summary>
/// Converts the assistant's optional, strictly typed action block into user-click-only UI.
/// Marker syntax: [[launcher-actions]]{"actions":[{"type":"page","target":"settings/directories"}]}[[/launcher-actions]]
/// No action is ever dispatched while parsing/rendering.
/// </summary>
public sealed partial class AiChatDrawerPane
{
    internal Func<Task>? CheckUpdateRequested { get; set; }
    internal Func<Task>? RefreshRepositoriesRequested { get; set; }
    private const int AiActionsCountLimit = 4;

    private enum AiSuggestionKind { Page, Folder, Command }
    private sealed record AiSuggestion(AiSuggestionKind Kind, string Target, string LabelKey, string Fallback,
        AiIssueDraft.IssueQuote? Quote = null);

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
    internal string CleanAssistantTextAndRenderActions(string finalizedAssistantText, Panel actionPanel, string? prompt = null,
        AiImportReceipt? imports = null)
    {
        ArgumentNullException.ThrowIfNull(actionPanel);
        string text = finalizedAssistantText ?? string.Empty;
        actionPanel.Children.Clear();
        string cleaned = AiReplyPresentation.StripActions(text, out string? payload);
        var suggestions = new List<AiSuggestion>();
        if (payload is not null) suggestions.AddRange(ParseAiSuggestions(payload));
        if (!_settings.AllowLauncherTools)
            suggestions.RemoveAll(s => s.Kind == AiSuggestionKind.Command && s.Target != "report-issue");
        if (prompt is not null && AiReplyPresentation.RequestsIssue(prompt) && suggestions.All(s => s.Target != "report-issue"))
            suggestions.Insert(0, new(AiSuggestionKind.Command, "report-issue", "aiReportIssue", "起草问题报告"));
        // Receipts come from completed local operations only. Never parse a path, UI label
        // or command out of a tool payload. Keep the two management pages within the cap.
        void AddReceipt(string key, string message)
        {
            var note = new TextBlock
            {
                Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                FontSize = 13, Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["AiTextBrush"]
            };
            AutomationProperties.SetAutomationId(note, key);
            actionPanel.Children.Add(note);
            AnimateMessageEntry(note);
        }
        void OfferPage(string page)
        {
            suggestions.RemoveAll(s => s.Kind == AiSuggestionKind.Page &&
                (s.Target == page || s.Target == "settings/" + page));
            suggestions.Insert(0, new(AiSuggestionKind.Page, page, "aiActionPage_" + page, GetPageFallback(page)));
        }
        if (imports is not null)
        {
            if (imports.Mods) OfferPage("mods");
            if (imports.SaveSlots.Count > 0 || imports.CheckSaves) OfferPage("saves");
            if (imports.SaveSlots.Count > 0)
                AddReceipt("AiImportedSlots", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    T("aiImportedSlots", "已在存档库中读回槽位 {0}。如需在下次启动时使用，请在「存档」中选择该进度，点「设为默认」或「重新应用此存档」。"),
                    string.Join(", ", imports.SaveSlots)));
            if (imports.CheckSaves)
                AddReceipt("AiImportedCheck", T("aiImportedCheck", "部分写入结果未能核实，请先在「存档」中核对进度，避免重复导入。"));
            if (imports.Mods) AddReceipt("AiImportedMods", T("aiModImportDone", "已导入本地 Mod"));
        }
        if (suggestions.Count == 0)
            return cleaned;

        var row = new Grid { ColumnSpacing = 6, RowSpacing = 5, Margin = new Thickness(0, 6, 0, 0) };
        int columns = Math.Min(suggestions.Count, 2);
        for (int i = 0; i < columns; ++i) row.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (AiSuggestion suggestion in suggestions.Take(AiActionsCountLimit))
        {
            string label = ResolveActionText(suggestion.LabelKey, suggestion.Fallback);
            var button = new Button
            {
                Content = new TextBlock { Text = label, FontSize = 12.5, TextWrapping = TextWrapping.Wrap },
                MinHeight = 30, HorizontalAlignment = columns == 1 ? HorizontalAlignment.Left : HorizontalAlignment.Stretch,
                Padding = new Thickness(9, 4, 9, 4),
                Background = (Microsoft.UI.Xaml.Media.Brush)Resources["AiAccentSoftBrush"],
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["AiOnAccentSoftBrush"],
                CornerRadius = ComposerBar.CornerRadius,
                Tag = suggestion
            };
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetAutomationId(button, "AiSuggestedAction_" + suggestion.Kind + "_" + suggestion.Target.Replace('/', '_'));
            if (suggestion.Target == "report-issue")
                button.Click += async (_, _) => await ShowIssueDraftAsync(cleaned, prompt ?? "", suggestion.Quote);
            else button.Click += SuggestedAction_Click;
            int index = row.Children.Count;
            if (index % columns == 0) row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(button, index / columns);
            Grid.SetColumn(button, index % columns);
            row.Children.Add(button);
        }

        actionPanel.Children.Add(row);
        AnimateMessageEntry(row);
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
                else if (type == "command" && (HasExactProperties(action, "type", "target") ||
                         HasExactProperties(action, "type", "target", "quote")) && AiReplyPresentation.KnownCommand(target))
                {
                    AiIssueDraft.IssueQuote? quote = null;
                    if (action.TryGetProperty("quote", out var quoteElement)) quote = ParseIssueQuote(quoteElement);
                    suggestion = target switch
                    {
                        "check-launcher-update" => new(AiSuggestionKind.Command, target, "aiCheckUpdate", "检查更新"),
                        "refresh-repositories" => new(AiSuggestionKind.Command, target, "aiRefreshRepos", "刷新仓库"),
                        "report-issue" => new(AiSuggestionKind.Command, target, "aiReportIssue", "起草问题报告", quote),
                        _ => null
                    };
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

    private static AiIssueDraft.IssueQuote? ParseIssueQuote(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !HasExactProperties(element, "title", "url", "bodyPreview") ||
            !element.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String ||
            !element.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String ||
            !element.TryGetProperty("bodyPreview", out var body) || body.ValueKind != JsonValueKind.String)
            return null;
        string titleText = title.GetString() ?? "";
        string urlText = url.GetString() ?? "";
        string bodyText = body.GetString() ?? "";
        if (titleText.Length is < 1 or > 180 || urlText.Length is < 1 or > 512 || bodyText.Length is < 1 or > 600)
            return null;
        if (!Uri.TryCreate(urlText, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host is not ("vi.ramirinko.top" or "vix.ramirinko.top")) return null;
        string? author = null;
        string? commentId = null;
        if (element.TryGetProperty("authorNickname", out var authorElement) && authorElement.ValueKind == JsonValueKind.String)
            author = authorElement.GetString();
        if (element.TryGetProperty("commentId", out var commentElement) && commentElement.ValueKind == JsonValueKind.String)
            commentId = commentElement.GetString();
        return new AiIssueDraft.IssueQuote(titleText, urlText, bodyText, author, commentId);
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

    private async void SuggestedAction_Click(object sender, RoutedEventArgs args)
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

        if (suggestion.Kind == AiSuggestionKind.Command)
        {
            if (!_settings.AllowLauncherTools || _isStreaming || sender is not Button button) return;
            button.IsEnabled = false;
            try
            {
                if (suggestion.Target == "check-launcher-update" && CheckUpdateRequested is { } check)
                {
                    _orchestrator.LocalProtocolDispatch?.Invoke(new LauncherProtocolRequest(LauncherProtocolActivation.OpenPage, Target: "settings/updates"));
                    await check();
                }
                else if (suggestion.Target == "refresh-repositories" && RefreshRepositoriesRequested is { } refresh)
                {
                    await refresh();
                    if (_isOpen && !_isClosing)
                        _orchestrator.LocalProtocolDispatch?.Invoke(new LauncherProtocolRequest(LauncherProtocolActivation.OpenPage, Target: "repository-picker"));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { ShowErrorInfoBar("action", T("aiActionFailed", "操作未完成，请重试"), null); }
            finally { button.IsEnabled = true; }
            return;
        }
        if (suggestion.Kind == AiSuggestionKind.Folder && AiKnownFolders.TryGetValue(suggestion.Target, out var folder))
            LauncherPaths.RevealInExplorer(folder.Path);
    }
}
