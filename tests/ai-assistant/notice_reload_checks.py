"""Source-contract checks for the AI notice/reload UI; these do not replace live WinUI/UIA checks."""
from pathlib import Path
import gzip
import json
import re
import unittest
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
DRAWER = (ROOT / 'src/Ai/AiChatDrawerPane.xaml.cs').read_text('utf-8')
XAML = (ROOT / 'src/Ai/AiChatDrawerPane.xaml').read_text('utf-8')
SETTINGS = (ROOT / 'src/Settings/AiIntegrationPane.xaml.cs').read_text('utf-8')
SETTINGS_XAML = (ROOT / 'src/Settings/AiIntegrationPane.xaml').read_text('utf-8')
ORCHESTRATOR = (ROOT / 'src/Ai/AiChatOrchestrator.cs').read_text('utf-8')
STRINGS = json.loads((ROOT / 'launcher-strings.json').read_text('utf-8'))
LOCALES = ('zh-CN', 'zh-Hant', 'en', 'ja')
NEW_KEYS = ('aiNoticeTitle', 'aiNoticeAccept', 'aiOfficialConversationNotice', 'aiReloadLocalCapabilities', 'aiLocalCapabilitiesReloadHint',
            'aiLocalCapabilitiesReloading', 'aiLocalCapabilitiesReloadCancelled', 'aiLocalCapabilitiesReloadFailed',
            'aiLocalCapabilitiesReloaded', 'aiLocalSkillsDirectoryMissing', 'aiLocalSkillsSkipped',
            'aiSessionsRecent', 'aiSessionsCollapse', 'aiDrawerNewChat')


def method(source, name):
    start = source.index(name + '(')
    start = source.index('{', start)
    # The relevant methods use balanced interpolation braces as well as statement braces.
    depth = 0
    for end in range(start, len(source)):
        if source[end] == '{': depth += 1
        elif source[end] == '}':
            depth -= 1
            if depth == 0: return source[start:end + 1]
    raise AssertionError('Unclosed method ' + name)


class AiNoticeReloadContracts(unittest.TestCase):
    def test_local_overview_reads_disk_without_migration(self):
        source = (ROOT / 'src/Ai/AiChatDrawerPane.LocalOverview.cs').read_text('utf-8')
        overview = method(source, 'BuildLocalOverviewAsync')
        self.assertIn('LauncherSettingsStore.Load(persistMigration: false)', overview)
        self.assertNotIn('LauncherSettingsStore.Current', overview)
        self.assertNotIn('LauncherSettingsStore.Reload', overview)

    def test_deleting_an_active_session_revokes_its_writer_before_removing_history(self):
        sessions = (ROOT / 'src/Ai/AiChatDrawerPane.Sessions.cs').read_text('utf-8')
        deletion = method(sessions, 'private async Task DeleteConversationSessionAsync')
        self.assertIn('_activeTurnRecovery ?? RecoveryStore', deletion)
        self.assertLess(deletion.index('scope != _activeConversationScope'), deletion.index('recovery.Delete('))
        self.assertLess(deletion.index('if (!recovery.Delete(id, preventFurtherSaves: current))'),
                        deletion.index('ConversationStore.Delete(mode, id)'))
        self.assertLess(deletion.index('_lastOperation = null'), deletion.index('await ResetConversationAsync()'))
        self.assertIn('_activeTurnRecovery = store;', DRAWER)
        self.assertIn('_activeTurnRecovery = null;', DRAWER)

    def test_tab_cycle_includes_memory_management_link(self):
        self.assertIn('new HyperlinkButton', DRAWER)
        self.assertIn('if (child is ButtonBase button) yield return button;', DRAWER)
        self.assertIn('TranscriptButtons(MessagesPanel)', DRAWER)
        self.assertIn('.Concat(ActivityButtons)', DRAWER)

    def test_xaml_parses(self):
        ET.fromstring(XAML)
        ET.fromstring(SETTINGS_XAML)

    def test_session_navigation_is_separate_from_the_chat_header(self):
        root = ET.fromstring(XAML)
        name = '{http://schemas.microsoft.com/winfx/2006/xaml}Name'
        nodes = {node.get(name): node for node in root.iter() if node.get(name)}
        rail = list(nodes['SessionRail'].iter())
        self.assertIn(nodes['NewChatButton'], rail)
        self.assertLess(rail.index(nodes['NewChatButton']), rail.index(nodes['SessionsScroll']))
        self.assertNotIn(nodes['ConversationSessionsButton'], rail)
        self.assertIn(nodes['ConversationSessionsButton'], list(nodes['PaneSurface'].iter()))
        self.assertEqual(nodes['SessionRail'].get('Visibility'), 'Collapsed')

    def test_reopening_an_unchanged_scope_keeps_the_active_conversation(self):
        opening = method(DRAWER, 'internal void Open')
        closing = method(DRAWER, 'internal void Dismiss')
        self.assertEqual(opening.count('ResetConversationAsync('), 1)
        self.assertRegex(opening, r'if \(_activeConversationScope != ConversationScope\(_settings\)\)\s+_ = ResetConversationAsync\(\)')
        self.assertNotIn('ResetConversationAsync', closing)
        self.assertNotIn('CancelActiveTurn', closing)
        self.assertIn('_extraInstallCancellation?.Cancel()', closing)

    def test_no_fixed_or_stale_banner(self):
        self.assertNotIn('OfficialDisclosureBanner', XAML + DRAWER)
        for locale in LOCALES:
            self.assertNotIn('aiDisclosureShort', STRINGS[locale])

    def test_all_new_keys_and_format_parameters_have_four_locales(self):
        for key in NEW_KEYS:
            placeholders = None
            for locale in LOCALES:
                self.assertTrue(STRINGS[locale].get(key), (locale, key))
                current = re.findall(r'\{\d+(?::[^{}]+)?\}', STRINGS[locale][key])
                if placeholders is None: placeholders = current
                self.assertEqual(placeholders, current, (locale, key))

    def test_chinese_notice_is_the_requested_copy(self):
        expected = '⚠正在使用Ramirinko站点的鲸鲸进行对话，您的对话内容会被上传至Ramirinko站点进行审核。不要尝试虐待，滥用，非法反代站点的API，否则您可能会被永久禁止使用官方AI助手。（若想更自由的使用AI，请前往配置自己的人工智能API，自定义的API不受任何限制，也不上传会话内容归Ramirinko监管）'
        self.assertEqual(expected, STRINGS['zh-CN']['aiOfficialConversationNotice'])
        self.assertIn(expected, ORCHESTRATOR)

    def test_compressed_resource_is_in_sync(self):
        self.assertEqual(json.loads(gzip.decompress((ROOT / 'Resources/compiled/launcher-strings.json.gz').read_bytes())), STRINGS)

    def test_official_notice_blocks_chat_until_acknowledged(self):
        self.assertIn('NeedsAcknowledgement => _settings.Mode == AiServiceMode.Official && !_officialAcknowledged', DRAWER)
        self.assertNotIn('_officialAcknowledged = false;', DRAWER)
        self.assertIn('_officialAcknowledged = NoticeStore.HasAccepted(uid);', DRAWER)
        self.assertIn('NoticeStore.TryAccept(uid)', DRAWER)
        self.assertIn('ChatAlerts.Visibility = ChatScrollViewer.Visibility = ChatFooter.Visibility', DRAWER)
        self.assertIn('Click="AcceptNoticeButton_Click"', XAML)
        self.assertIn('IsTextSelectionEnabled="True"', XAML)
        self.assertEqual(STRINGS['zh-CN']['aiNoticeAccept'], '我已知晓')
        self.assertNotIn('MessagesPanel.Children.Insert(0, _officialDisclosureMessage)', DRAWER)
        self.assertEqual(DRAWER.count('_officialAcknowledged = true;'), 1)

    def test_manual_and_diagnostic_sends_are_guarded(self):
        body = DRAWER[DRAWER.index('    private async Task SendCurrentInputAsync('):DRAWER.index('    private void ShowErrorInfoBar')]
        self.assertLess(body.index('if (NeedsAcknowledgement) return;'), body.index('AppendUserBubble(transcriptText);'))
        self.assertIn('if (NeedsAcknowledgement || !ready)', DRAWER)
        self.assertIn('turnGeneration != _conversationGeneration', body)

    def test_conversation_switch_releases_fade_and_uses_final_reply(self):
        fade = DRAWER[DRAWER.index('private async Task FadeAndClearMessagesAsync'):]
        self.assertLess(fade.index('storyboard.Stop();'), fade.index('MessagesPanel.Opacity = 1;'))
        self.assertIn('AiReplyPresentation.FinalAnswer(_orchestrator.History, turnStart)', DRAWER)
        self.assertNotIn('string.Concat(_orchestrator.History.Skip(turnStart)', DRAWER)
        self.assertNotIn('finalText = streamedBuffer.Snapshot()', DRAWER)
        self.assertIn('if (LastReplySucceeded && (!_isOpen || _isClosing)', DRAWER)
        self.assertIn('string.IsNullOrWhiteSpace(assistantBubbleText.Text)', DRAWER)

    def test_tool_preamble_handoff_is_ordered_and_revocable(self):
        note = DRAWER[DRAWER.index('async Task CommitPreambleAsync'):DRAWER.index('OnToolPreambleAsync = CommitPreambleAsync')]
        self.assertLess(note.index('!ActiveTurn()'), note.index('previewTimer.Stop()'))
        self.assertLess(note.index('streamedBuffer = new AiStreamPreview()'), note.index('timeline.InsertNote('))
        self.assertLess(note.index('timeline.InsertNote('), note.index('committed.TrySetResult()'))
        self.assertIn('committed.Task.WaitAsync(token)', note)
        self.assertIn('sender != previewTimer', DRAWER)
        self.assertIn('buffer == streamedBuffer', DRAWER)
        self.assertIn('follow != _transcriptFollow || !follow.Following', DRAWER)
        self.assertLess(ORCHESTRATOR.index('arguments.Add(ParseArgsObject('), ORCHESTRATOR.index('await beforeTools('))
        self.assertLess(ORCHESTRATOR.index('await beforeTools('), ORCHESTRATOR.index('callbacks.OnToolUpdate?.Invoke('))

    def test_new_conversation_and_diagnosis_use_the_same_reset(self):
        self.assertIn('await ResetConversationAsync()', DRAWER[DRAWER.index('private async void NewChatButton_Click'):DRAWER.index('private async Task ResetConversationAsync')])
        error_entry = DRAWER[DRAWER.index('internal async Task OpenWithErrorContextAsync'):DRAWER.index('private void UpdatePendingErrorBanner')]
        self.assertLess(error_entry.index('await ResetConversationAsync()'), error_entry.index('await SendCurrentInputAsync('))
        reset = DRAWER[DRAWER.index('private async Task ResetConversationAsync'):DRAWER.index('private void SynchronizeOfficialDisclosure')]
        self.assertLess(reset.index('await completion.Task'), reset.index('ActivateConversationSession(session)'))
        self.assertIn('SynchronizeOfficialDisclosure();', reset)

    def test_language_change_updates_notice_and_settings(self):
        localization = DRAWER[DRAWER.index('internal void ApplyLocalization'):DRAWER.index('private string T(')]
        self.assertIn('SynchronizeOfficialDisclosure();', localization)
        localization = SETTINGS[SETTINGS.index('internal void ApplyLocalization'):SETTINGS.index('private string T(')]
        self.assertIn('T("aiOfficialConversationNotice",', localization)
        self.assertIn('T("aiOfficialDisclosure",', localization)
        self.assertIn('RenderLocalReloadStatus();', localization)
        for locale in LOCALES:
            self.assertIn('7', STRINGS[locale]['aiOfficialDisclosure'])

    def test_notice_not_in_model_history(self):
        core = ORCHESTRATOR[:ORCHESTRATOR.index('internal sealed class AiLocalCapabilitiesSnapshot')]
        self.assertNotIn('ConversationNotice', core)
        self.assertNotIn('aiOfficialConversationNotice', core)

    def test_reload_button_has_focus_and_corner_hooks(self):
        self.assertIn('AutomationProperties.AutomationId="AiReloadLocalCapabilitiesButton"', SETTINGS_XAML)
        focus = SETTINGS[SETTINGS.index('internal Control[] FocusStops()'):SETTINGS.index('internal void ApplyPalette')]
        corner = SETTINGS[SETTINGS.index('internal void ApplyCornerRadius'):SETTINGS.index('internal void ApplyLocalization')]
        self.assertIn('ReloadLocalCapabilitiesButton', focus)
        self.assertIn('ReloadLocalCapabilitiesButton', corner)

    def test_refresh_uses_safe_shared_entry_and_refreshes_paths(self):
        body = SETTINGS[SETTINGS.index('private async void ReloadLocalCapabilitiesButton_Click'):SETTINGS.index('private void OpenSkillsDirButton_Click')]
        self.assertIn('AiChatOrchestrator.ReloadLocalCapabilitiesAsync(timeout.Token)', body)
        self.assertIn('RefreshLocalMcpAndSkillsPaths()', body)
        self.assertIn('SkillsDirBox.Text = _lastReloadSnapshot.SkillsPath', body)
        self.assertNotIn('ex.Message', body)
        for state in ('loading', 'success', 'failed', 'cancelled'):
            self.assertIn('"' + state + '"', body)

    def test_external_stdio_limitation_is_explicit_in_four_languages(self):
        for locale in LOCALES:
            hint = STRINGS[locale]['aiLocalCapabilitiesReloadHint']
            for term in ('.agents/skills', 'stdio', 'LauncherVI --mcp', 'tools/list'):
                self.assertIn(term, hint, locale)

    def test_whale_resources_and_thinking_row_remain(self):
        self.assertIn('danmaku-whale-level-2.png', XAML)
        self.assertIn('x:Name="ActivityRow"', XAML)
        self.assertIn('(_tailFrame + 1) % 24', DRAWER)
        self.assertTrue((ROOT / 'assets/themeplayer/ai/danmaku-whale-level-2.png').exists())


if __name__ == '__main__':
    unittest.main(verbosity=2)
