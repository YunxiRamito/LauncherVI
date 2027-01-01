from pathlib import Path
import re, sys
import struct
import xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[2]
launcher=root/'src/Ai/AiChatDrawerPane.xaml'
code=(root/'src/Ai/AiChatDrawerPane.xaml.cs').read_text('utf-8')
xaml=launcher.read_text('utf-8')
site = Path(sys.argv[1]) if len(sys.argv) > 1 else next((parent/'gta6-pc-port-dashboard/assets' for parent in root.parents if (parent/'gta6-pc-port-dashboard/assets/danmaku-activity.js').is_file()), None)
if site is None:
    print('[SKIP] Sibling website source is unavailable. Pass the website assets directory to check parity.')
else:
    activity = (site/'danmaku-activity.js').read_text('utf-8')
    widgets = (site/'i18n-widgets.js').read_text('utf-8')
langs=('zh-CN','zh-Hant','en','ja')
checks=[]
def check(ok,name):
 checks.append((ok,name)); print(f"[{'PASS' if ok else 'FAIL'}] {name}")
def resource(key): return dict(re.findall(r'<x:String x:Key="'+re.escape(key)+r'\.([^\"]+)">(.*?)</x:String>',xaml))
def site_array(section,key):
 body=activity.split('const '+section+' = {',1)[1].split('\n  };',1)[0]
 line=re.search(r'^    '+re.escape(key)+r': \[(.*)\],?$',body,re.M).group(1)
 return re.findall(r"'((?:[^'\\]|\\.)*)'",line)
# Thinking label is copied from danmaku.js + i18n-widgets.js, preserving website locale order.
if site is not None:
    think=resource('aiActivityThinking')
    widget=re.search(r"'widgets.danmaku.thinking': \[(.*?)\]",widgets).group(1)
    widget=re.findall(r"'((?:[^'\\]|\\.)*)'",widget)
    expected=dict(zip(langs,('哦鲸鲸思考中…',widget[2],widget[0],widget[1])))
    check(think==expected,'Thinking label matches website Ohjingjing copy in all four locales')
    for key,section,row in [('aiActivityTool','LABELS','tool'),('aiActivitySkill','LABELS','skill'),('aiActivityWriting','LABELS','writing')]:
     check(resource(key)==dict(zip(langs,site_array(section,row))),f'{key} uses the official four-language activity labels')
    for key,cn in [('aiActivityThink1','嗯…让我捋捋'),('aiActivityThink2','理一理逻辑'),('aiActivityThink3','脑内跑火车'),('aiActivityThink4','等下，有画面了')]:
     pool=activity.split('const POOLS = {',1)[1]
     rows=re.findall(r'\["(.*?)","(.*?)","(.*?)","(.*?)"\]',pool)
     check(resource(key)==dict(zip(langs,next(r for r in rows if r[0]==cn))),f'{key} rotates source copy from danmaku-activity.js')
check('_reduceMotion || !_activityActive' in code and 'ShowActivityTerminal("stopped")' in code and 'ShowActivityTerminal("error")' in code,'Reduced motion and stopped/error terminal states are handled')
sprite = 'assets/themeplayer/ai/danmaku-whale-level-2.png'
png = (root/sprite).read_bytes()
check(png.startswith(b'\x89PNG\r\n\x1a\n') and struct.unpack('>II', png[16:24]) == (6 * 120, 4 * 96),
      'Whale sheet contains the expected 6 by 4 frame layout')
icon = next((element for element in ET.parse(launcher).iter() if element.get('UriSource') == 'ms-appx:///' + sprite), None)
check(icon is not None and icon.get('ShowAsMonochrome') == 'True' and icon.get('Foreground') == '{StaticResource AiAccentStrongBrush}',
      'Whale icon loads the published sprite and follows the launcher accent')
check('(_tailFrame + 1) % 24' in code and '(_tailFrame % 6) * 25' in code and '(_tailFrame / 6) * 20' in code,
      'WinUI advances all 24 frames across both axes')
project = ET.parse(root/'LauncherVI.csproj')
content = project.findall(f".//Content[@Include='{sprite}']")
check(len(content) == 1 and content[0].get('CopyToPublishDirectory') in ('Always', 'PreserveNewest'),
      'Release publishes the PNG as Content, including when the SDK excludes it from None')
installer = (root/'tools/build-installer.ps1').read_text('utf-8')
payload = (root/'tools/LauncherPayload.ps1').read_text('utf-8')
validator = payload.partition('function Assert-LauncherAppOnlyZip {')[2].partition('\n}')[0]
required = validator.partition('$requiredInZip = @(')[2].partition(')')[0]
check(f"$script:LauncherWhaleSprite = '{sprite}'" in payload
      and "Test-Path -LiteralPath (Join-Path $appDir $script:LauncherWhaleSprite) -PathType Leaf" in installer
      and 'Assert-LauncherAppOnlyZip -Path $zip -Payload $payloadSplit' in installer
      and '$script:LauncherWhaleSprite' in required and '$seen.Contains($requiredEntry)' in validator,
      'Installer checks the whale sprite in both the publish directory and the update ZIP')
start = code.partition('private void StartActivity(')[2].partition('private void ShowActivityTerminal(')[0]
check('bool entering = !_activityActive ||' in start.partition('_activityActive = true;')[0]
      and 'AnimateActivityRow(show: true)' in start and '_activityStoryboard?.Stop()' in code,
      'A new phase can cancel an unfinished exit even while the previous row is visible')
motion = code.partition('private void UpdateActivityMotion()')[2].partition('private void AdvanceActivity()')[0]
check('_reduceMotion' in motion and '_activityTimer.Stop()' in motion and 'TailOffset.X = 0' in motion and 'TailOffset.Y = 0' in motion,
      'Reduced motion keeps the first whale frame visible without running the timer')
timeline = (launcher.parent/'AiChatDrawerPane.Timeline.cs').read_text('utf-8')
think = timeline.partition('internal void Think()')[2].partition('internal void Trimmed()')[0]
check('_pane.StartActivity(summary)' in think and 'ToolLabel(_pendingTool)' in think and 'aiSummarizeResult' in think
      and 'timeline.Tool(update)' in code and 'timeline.Think()' in code, 'Thinking, tools and results use the resolved timeline label')
check('TransitionStatus(ActivityDetail, summary)' in start and '_pane.TransitionStatus(_title, text' in timeline
      and 'ActivityDetail.Text =' not in timeline and 'Color.FromArgb(0, muted.R' in code,
      'Live and completed labels share a fade and transparent left-to-right reveal')
check('target.ActualWidth * Math.Clamp(x + .30' in code and 'target.Clip = null' in code,
      'A line-wide clip keeps punctuation behind the sweep until the final glyphs reveal')
check('CompositionTarget.Rendering -= RenderStatusTransition' in code and '_statusTarget == target && _nextStatus == text' in code,
      'Repeated labels do not restart the sweep and rendering detaches on completion')
check('_pane.ActivityHost.Children.Remove(activity)' in think and 'ActivityRow.Parent' not in motion,
      'The initial collapsed row can join its timeline and start animating before Parent resolves')
check('_elapsed.Start()' in think and '_elapsed.Stop()' in timeline and 'AddStep(' not in think and 'aiActivityWaiting' not in timeline,
      'Thinking resumes after streamed text without creating model-call rows')
check('_body.Children.Count == 0' in timeline and 'Grid.SetColumn(_arrow, 1)' in timeline
      and timeline.index('_body.Children.Add(button)') < timeline.index('_arrow.Visibility = Visibility.Visible'),
      'Only real details enable the right-hand disclosure arrow')
check('update.Duration' in timeline and 'TotalMilliseconds: >= 100' in timeline and 'Grid.SetColumn(clock, 2)' in timeline,
      'Right aligned times come from the executor and suppress sub-100ms calls')
check('button.Flyout = new Flyout' in timeline and 'update.Summary' not in timeline and 'update.CallId' not in timeline
      and 'awaiting_user_confirmation' in timeline and 'Expand(true)' in timeline,
      'Tool details exclude raw summaries and IDs and flag confirmations or failures')
for key in ('aiListSkills', 'aiReadSkill', 'aiOtherTool'):
    check(set(resource(key)) == set(langs) and key in timeline, f'{key} has short labels in all four locales')
star = (launcher.parent/'AiActivityStar.xaml.cs').read_text('utf-8')
entry = (root/'src/MainWindow/MainWindow.AiEntry.cs').read_text('utf-8')
check('LastReplySucceeded = false;' in code and 'LastReplySucceeded = !string.IsNullOrWhiteSpace(finalText)' in code
      and 'AiChatDrawer.LastReplySucceeded' in entry and 'if (succeeded)' in star,
      'Only a successful reply triggers the star pulse')
check('bool finishing = _busy && !busy' in star and 'if (_cycle == finish)' in star
      and star.index('double trail = Trail.Offset') < star.index('StopCycle();',star.index('private void FinishCycle(')),
      'Star completion continues the in-flight fill and a new turn can interrupt it')
intro = code.partition('private void PrepareDrawerIntro()')[2].partition('private void AnimateDrawer(')[0]
mask = next(el for el in ET.parse(launcher).iter() if el.get('{http://schemas.microsoft.com/winfx/2006/xaml}Name') == 'IntroMask')
check(mask.get('Grid.RowSpan') == '4' and mask.get('Visibility') == 'Collapsed'
      and any(el.tag == '{using:LauncherVI}AiActivityStar' for el in mask.iter()),
      'The intro uses the entry star across the drawer, initially hidden')
check('if (_introSeen) return;' in intro and '_introSeen = true;' in intro and '_introSeen = false' not in code
      and 'if (fromEntry) PrepareDrawerIntro()' in code and 'Open(returnFocus, reduceMotion, fromEntry: false)' in code,
      'The intro runs once per launcher session and skips diagnostic entry')
check('_reduceMotion || _highContrast || IsBusy' in intro and 'AppearanceMotionEffects.Speed' in intro
      and 'IntroMask.Visibility = Visibility.Collapsed' in intro and 'intro?.Stop()' in intro,
      'The mask respects motion, accessibility and active replies, then releases hit testing')
check(all('EndDrawerIntro();' in code.split(marker, 1)[1].split('}', 1)[0]
          for marker in ('IntroMask.PointerPressed +=', 'private void Drawer_PreviewKeyDown', 'internal void Dismiss()', 'Unloaded +=')),
      'Pointer, keyboard, dismissal and unload can all interrupt the intro')
settled = code.partition('private void FinishDrawerAnimation(')[2]
check(intro.index('IntroStar.Visibility = Visibility.Visible') < intro.index('IntroMask.UpdateLayout()')
      < intro.index('CompositionTarget.Rendering += BeginIntroOnFrame') < intro.index('IntroStar.AddIntro(')
      and 'CompositionTarget.Rendering -= BeginIntroOnFrame' in intro.partition('private void EndDrawerIntro()')[2],
      'Wait for layout before drawing the full-size stars and release the rendering callback on skip')
check('IntroStar.Visibility = Visibility.Visible' not in intro.partition('private void PlayDrawerIntro()')[0]
      and settled.index('PaneTransform.ScaleX = PaneTransform.ScaleY = 1') < settled.index('if (show) PlayDrawerIntro();')
      and 'IntroScale' not in xaml, 'The first star frame renders at native size only after drawer zoom completes')
saves = (root / 'src/Repository/LauncherRepositoryPane.xaml.cs').read_text('utf-8')
refresh = saves.partition('private async Task RefreshSavesAsync(')[2].partition('private void FinishSaveRefresh(')[0]
check('void RefreshSaves(bool recover = false)' in saves and
      saves.count('RefreshSaves(recover: true)') == 1 and
      'SavesRefresh_Click(object sender, RoutedEventArgs args) => RefreshSaves(recover: true)' in saves and
      'bool discover = settings.Saves.Profile == 0 && settings.Saves.Dir.Length == 0;' in refresh and
      refresh.count('EnsureReplacementsRecovered(') == 1 and
      re.search(r'if \(recover && !discover\)\s+LauncherSaves\.EnsureReplacementsRecovered\(_saveAccess, currentSavesDir\);',
                refresh) is not None and
      'recovery: recover && discover ? _saveAccess : null' in refresh,
      'AI navigation and automatic refresh leave interrupted saves untouched until a local refresh')
save_actions = (root / 'src/Repository/LauncherRepositoryPane.Saves.cs').read_text('utf-8')
engine = (root / 'src/Engine/LauncherSaves.cs').read_text('utf-8')
scan = engine.partition('internal static SlotList ReadSlotChoices(')[2].partition('internal static string ProfileHome(')[0]
check('Profile = settings.Saves.Profile' in save_actions and
      'live.Saves.Profile == snapshot.Saves.Profile' in save_actions and
      'if (!SameSaveContext(snapshot)' in saves and
      'var snapshot = SaveSnapshot(live)' in refresh and
      'LauncherSaves.ReadSlotChoices(settings, repo' in refresh and
      'ResolveSavesDirFor(settings, repo)' in refresh and
      'RefreshProfiles(' not in scan and 'LauncherRuntime.Settings' not in scan,
      'Background save scans use the captured profile and discard stale rows after switching profiles')
print(f'Whale activity checks: {sum(ok for ok,_ in checks)} passed, {sum(not ok for ok,_ in checks)} failed.')
sys.exit(any(not ok for ok,_ in checks))
