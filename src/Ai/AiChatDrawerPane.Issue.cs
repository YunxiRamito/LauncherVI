using LauncherVI.Ai;
using LauncherVI.Mcp;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private bool _issueDialogOpen;

    private async Task ShowIssueDraftAsync(string cleaned, string userText = "", AiInvestigationState? incident = null,
        AiIssueDraft.IssueQuote? quotedContext = null)
    {
        if (_issueDialogOpen || !_isOpen || _isClosing || XamlRoot is not { } root) return;
        _issueDialogOpen = true;
        int generation = _conversationGeneration;
        try
        {
            string Sanitize(string value) => AiConversationStore.Scrub(value,
                _settings.Mode == AiServiceMode.Custom ? _settings.GetDecryptedApiKey() : null);
            string version = AiIssueDraft.VersionHeader(LauncherBuildInfo.DisplayVersion);
            IReadOnlyList<AiIssueDraft> drafts = [AiIssueDraft.Empty(version)];
            bool generating = true;
            bool failed = false;
            int selected = 0;
            var title = new TextBox
            {
                Header = T("aiIssueTitle", "标题"),
                PlaceholderText = T("aiIssueTitleHint", "请简述遇到的问题"),
                MaxLength = AiReplyPresentation.TitleLimit,
                Text = drafts[selected].Title
            };
            var body = new TextBox
            {
                Header = T("aiIssueBody", "问题描述"),
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                MaxLength = AiReplyPresentation.BodyLimit,
                Text = drafts[selected].Body,
                MinHeight = 104, MaxHeight = 224
            };
            ScrollViewer.SetVerticalScrollBarVisibility(body, ScrollBarVisibility.Auto);
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = T("aiIssueNotice", "发布后内容将公开。请核对 AI 草稿并移除隐私信息，选择渠道后在网页上确认提交。"),
                TextWrapping = TextWrapping.Wrap
            });
            var includeEvidence = new CheckBox
            {
                Content = T("aiIssueIncludeEvidence", "附加已确认的启动器诊断摘要"),
                IsChecked = false
            };
            AutomationProperties.SetAutomationId(includeEvidence, "AiIssueIncludeEvidence");
            var redraftWithEvidence = new Button
            {
                Content = T("aiIssueRedraftWithEvidence", "使用诊断摘要重新起草"),
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(redraftWithEvidence, "AiIssueRedraftWithEvidence");
            content.Children.Add(includeEvidence);
            content.Children.Add(redraftWithEvidence);
            AutomationProperties.SetAutomationId(title, "AiIssueTitle");
            AutomationProperties.SetAutomationId(body, "AiIssueBody");
            void AddSelector()
            {
                var picker = new LauncherComboBox
                {
                    Header = T("aiIssueSelect", "选择要上报的问题"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = drafts.Select((draft, i) => $"{i + 1}. {draft.Preview}").ToArray(),
                    SelectedIndex = selected
                };
                AutomationProperties.SetAutomationId(picker, "AiIssueSelector");
                picker.SelectionChanged += (_, _) =>
                {
                    int next = picker.SelectedIndex;
                    if (next < 0 || next >= drafts.Count || next == selected) return;
                    drafts[selected].Title = title.Text;
                    drafts[selected].Body = body.Text;
                    selected = next;
                    title.Text = drafts[selected].Title;
                    body.Text = drafts[selected].Body;
                };
                content.Children.Insert(1, picker);
            }
            content.Children.Add(title);
            content.Children.Add(body);
            var copyDraft = new Button { Content = T("aiIssueCopyDraft", "复制草稿") };
            AutomationProperties.SetAutomationId(copyDraft, "AiIssueCopyDraft");
            var export = new Button { Content = T("aiExportSummary", "另存脱敏诊断包") };
            var toolRow = new LauncherRankBadgeWrapPanel();
            var retry = new Button { Content = T("aiIssueRetry", "重新起草"), Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(retry, "AiIssueRetry");
            toolRow.Children.Add(retry);
            toolRow.Children.Add(copyDraft);
            if (_settings.AllowLauncherTools)
                toolRow.Children.Add(export);
            var validationHint = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["AiAccentStrongBrush"]
            };
            AutomationProperties.SetLiveSetting(validationHint, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            AutomationProperties.SetAutomationId(validationHint, "AiIssueValidationHint");
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            content.Children.Add(toolRow);
            content.Children.Add(validationHint);
            content.Children.Add(status);
            var dialog = new ContentDialog
            {
                XamlRoot = root, RequestedTheme = ActualTheme, Title = T("aiReportIssue", "起草问题报告"),
                Content = new ScrollViewer { Content = content, MaxHeight = Math.Max(180, root.Size.Height - 225) },
                PrimaryButtonText = "GitHub", SecondaryButtonText = T("aiIssueQA", "官网 QA"),
                CloseButtonText = T("cancel", "取消"), DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "AiIssueDraft");
            void Validate()
            {
                string trimmedTitle = title.Text.Trim();
                string trimmedBody = body.Text.Trim();
                title.IsReadOnly = body.IsReadOnly = generating;
                includeEvidence.IsEnabled = !generating && _settings.AllowLauncherTools;
                redraftWithEvidence.IsEnabled = includeEvidence.IsEnabled && includeEvidence.IsChecked == true;
                bool ready = !generating && export.IsEnabled && trimmedTitle.Length >= 3 && !string.IsNullOrWhiteSpace(body.Text) &&
                    trimmedBody != version;
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = ready;
                copyDraft.IsEnabled = !generating && (trimmedTitle.Length > 0 || trimmedBody.Length > 0 && trimmedBody != version);
                // A retry must never replace a manual edit.
                retry.Visibility = failed && trimmedTitle.Length == 0 && (trimmedBody.Length == 0 || trimmedBody == version)
                    ? Visibility.Visible : Visibility.Collapsed;
                retry.IsEnabled = export.IsEnabled && !generating;
                string hint = generating ? T("aiIssueGenerating", "AI 正在根据这段对话起草问题报告…")
                    : !export.IsEnabled ? T("aiIssueExporting", "正在生成脱敏诊断包，请稍候…")
                    : trimmedTitle.Length < 3 ? T("aiIssueTitleTooShort", "标题至少需要 3 个字符，才可提交到 GitHub 或官网 QA。")
                    : string.IsNullOrWhiteSpace(body.Text) || trimmedBody == version
                        ? T("aiIssueBodyRequired", "请补充具体问题描述（不能仅保留版本号），才可提交。")
                        : "";
                validationHint.Text = hint;
                validationHint.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            copyDraft.Click += (_, _) =>
            {
                try
                {
                    string safeTitle = Sanitize(title.Text).Trim();
                    string safeBody = Sanitize(body.Text).Trim();
                    string combined = string.IsNullOrEmpty(safeTitle) ? safeBody
                        : string.IsNullOrEmpty(safeBody) ? safeTitle
                        : safeTitle + Environment.NewLine + Environment.NewLine + safeBody;
                    var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    dp.SetText(combined);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                    SoundRequested?.Invoke(this, "selected");
                    status.Text = T("aiIssueDraftCopied", "已复制标题与正文到剪贴板，可直接粘贴到 GitHub 或官网 QA。");
                    status.Visibility = Visibility.Visible;
                }
                catch (Exception)
                {
                    status.Text = T("aiActionFailed", "操作未完成，请重试");
                    status.Visibility = Visibility.Visible;
                }
            };
            title.TextChanged += (_, _) => Validate();
            body.TextChanged += (_, _) => Validate();
            using var cancellation = new CancellationTokenSource();
            var lifetime = cancellation.Token;
            dialog.Closing += (_, _) => cancellation.Cancel();
            bool Current() => !lifetime.IsCancellationRequested && _isOpen && !_isClosing &&
                generation == _conversationGeneration && !ConversationScopeChanged(_settings);
            async Task GenerateAsync(bool withEvidence = false)
            {
                generating = true;
                failed = false;
                export.IsEnabled = false;
                status.Visibility = Visibility.Collapsed;
                Validate();
                IReadOnlyList<AiIssueDraft> reports = [];
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    if (LauncherAiSettingsStore.TryLoad(out var settings) && Current() && !IsBusy && !OfficialPaused && !NeedsAcknowledgement &&
                        (!withEvidence || _settings.AllowLauncherTools && settings.AllowLauncherTools) &&
                        !ConversationScopeChanged(settings) && _conversationMode == settings.Mode)
                    {
                        var dispatcher = DispatcherQueue;
                        string evidence = withEvidence ? await AiIssueEvidence.CollectAsync(settings, timeout.Token, incident) : "";
                        if (!Current() || withEvidence && (!includeEvidence.IsChecked.GetValueOrDefault() ||
                            !AiIssueEvidence.Allowed(settings))) throw new OperationCanceledException();
                        reports = await AiIssueDraftRequest.GenerateAsync(settings, userText, cleaned, version, _activityLanguage,
                            quota => dispatcher.TryEnqueue(() =>
                            {
                                if (!Current()) return;
                                ++_quotaGeneration;
                                _lastQuota = quota;
                                UpdateHeaderBadges();
                            }),
                            mod => dispatcher.TryEnqueue(() => { if (Current()) ApplyModeration(mod); }),
                            timeout.Token, evidence, quotedContext);
                    }
                }
                catch (Exception) { /* No partial drafts, provider errors or chat text in the form. */ }
                if (lifetime.IsCancellationRequested || _visibleAiDialog != dialog) return;
                if (!Current() || ConversationScopeChanged(LauncherAiSettingsStore.Load()))
                {
                    dialog.Hide();
                    return;
                }
                if (reports.Count > 0 && !timeout.IsCancellationRequested)
                {
                    drafts = reports;
                    if (drafts.Count > 1) AddSelector();
                    title.Text = drafts[0].Title;
                    body.Text = drafts[0].Body;
                }
                else
                {
                    failed = true;
                    status.Text = T("aiIssueDraftFailed", "未能生成草稿。可以重新起草，或直接填写标题和问题描述。");
                    status.Visibility = Visibility.Visible;
                }
                generating = false;
                export.IsEnabled = true;
                Validate();
            }
            dialog.Opened += async (_, _) => await GenerateAsync();
            retry.Click += async (_, _) => { if (!generating && failed) await GenerateAsync(); };
            includeEvidence.Checked += (_, _) =>
            {
                redraftWithEvidence.Visibility = Visibility.Visible;
                Validate();
            };
            includeEvidence.Unchecked += (_, _) =>
            {
                redraftWithEvidence.Visibility = Visibility.Collapsed;
                Validate();
            };
            redraftWithEvidence.Click += async (_, _) =>
            {
                if (!generating && includeEvidence.IsChecked == true)
                    await GenerateAsync(withEvidence: true);
            };
            export.Click += async (_, _) =>
            {
                var exportSettings = _settings;
                if (!AiIssueEvidence.Allowed(exportSettings) || !Current()) return;
                export.IsEnabled = false;
                Validate();
                try
                {
                    var picker = new Windows.Storage.Pickers.FileSavePicker
                    {
                        SuggestedFileName = $"LauncherVI-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}"
                    };
                    picker.FileTypeChoices.Add("JSON", [".json"]);
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, App.MainWindowHandle());
                    var file = await picker.PickSaveFileAsync();
                    if (file is null || !Current() || !AiIssueEvidence.Allowed(exportSettings)) return;
                    var token = cancellation.Token;
                    string report = await Task.Run(() =>
                        AiIssueEvidence.CollectAsync(exportSettings, token, localExport: true), token);
                    if (!Current() || !AiIssueEvidence.Allowed(exportSettings)) return;
                    await Windows.Storage.FileIO.WriteTextAsync(file, report);
                    status.Text = T("aiSummarySaved", "已保存到本地。分享前请再检查内容。");
                    status.Visibility = Visibility.Visible;
                }
                catch (OperationCanceledException) { }
                catch (Exception)
                {
                    status.Text = T("aiActionFailed", "操作未完成，请重试");
                    status.Visibility = Visibility.Visible;
                }
                finally { export.IsEnabled = true; Validate(); }
            };
            Validate();
            ContentDialogResult result = await ShowAiDialogAsync(dialog);
            if (result == ContentDialogResult.None || generating || ConversationScopeChanged(LauncherAiSettingsStore.Load()) || !_isOpen || _isClosing || generation != _conversationGeneration) return;
            // The two destinations only prefill a form. Submission happens in the browser.
            bool github = result == ContentDialogResult.Primary;
            string safeTitle = Sanitize(title.Text);
            string safeBody = Sanitize(body.Text);
            var uri = AiReplyPresentation.IssueUri(github, safeTitle, safeBody);
            if (await Windows.System.Launcher.LaunchUriAsync(uri))
            {
                // The browser still owns the final submit confirmation. Keep a bounded
                // GitHub watch candidate so a later startup can discover the created
                // issue by exact title and read public replies. Website QA remains a
                // prefilled form until its account API exposes a stable issue id.
                if (github)
                    AiIssueFollowUpStore.TrackGitHub(_conversationMode, _activeConversationScope, _activeLocalConversationId, safeTitle, safeBody);
                return;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception) { /* Never log draft text or the pre-filled URI. */ }
        finally { _issueDialogOpen = false; }
        if (_isOpen && !_isClosing)
            ShowErrorInfoBar("action", T("aiIssueOpenFailed", "无法打开上报页面，请重试"), null);
    }

}
