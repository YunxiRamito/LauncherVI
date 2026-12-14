from pathlib import Path
import re, sys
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
check('danmaku-whale-level-2.png' in xaml and '(_tailFrame + 1) % 24' in code and '(_tailFrame % 6) * 25' in code,'24-frame website tail sprite is clipped and advanced by the WinUI timer')
print(f'Whale activity checks: {sum(ok for ok,_ in checks)} passed, {sum(not ok for ok,_ in checks)} failed.')
sys.exit(any(not ok for ok,_ in checks))
