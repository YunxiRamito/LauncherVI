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
check('StartActivity("thinking")' in code and 'update.ToolName.Contains("skill"' in code and ' : "tool"' in code,'Thinking, tool and skill phases reach the activity row')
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
check(f"$whaleSprite = '{sprite}'" in installer and 'Join-Path $appDir $whaleSprite' in installer
      and '$whaleSprite' in installer.partition('$requiredInZip = @(')[2].partition(')')[0],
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
print(f'Whale activity checks: {sum(ok for ok,_ in checks)} passed, {sum(not ok for ok,_ in checks)} failed.')
sys.exit(any(not ok for ok,_ in checks))
