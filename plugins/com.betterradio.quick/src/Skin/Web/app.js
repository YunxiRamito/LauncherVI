'use strict';
const panel=$('#panel'), rows=$('#rows'), wait=ms=>new Promise(r=>setTimeout(r,ms));
let state, options={scope:0,motion:true,quality:'standard'}, paused=false, painted=false, opened='',anim, popupTimer;
const svg={
  skins:'M12 3a9 9 0 1 0 0 18c2 0 3-1 2-3s0-3 2-3h2c5 0 4-12-6-12M8 9h.4M12 7h.4M16 9h.4M7 13h.4',tick:'M4 12l5 5L20 6',key:'M2 5h20v14H2z M5 9h.2m3 0h.2m3 0h.2m3 0h.2m3 0h.2M5 12h.2m3 0h.2m3 0h.2m3 0h.2m3 0h.2M8 15h8',
  refresh:'M20 10a8.2 8.2 0 1 0-.7 5 M20 4v6h-6',about:'M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0M11 11h1v5m0-9v.3',
  manage:'M3 6h10m4 0h4M3 12h3m4 0h11M3 18h10m4 0h4 M17 6a2 2 0 1 1-4 0 2 2 0 0 1 4 0M10 12a2 2 0 1 1-4 0 2 2 0 0 1 4 0M17 18a2 2 0 1 1-4 0 2 2 0 0 1 4 0',
  login:'M5 12h14M12 5v14',logout:'M11 4H5v16h6m-1-8h11m-4-4 4 4-4 4',
  daily:'M6 6l12 12M6 18 18 6',default:'M8 5.5a.6.6 0 0 1 1-.5l10 6a1 1 0 0 1 0 2L9 19a.6.6 0 0 1-1-.5z'
};
const el=(tag,cls='',text='')=>Object.assign(document.createElement(tag),{className:cls,textContent:text});
function icon(n){
  const s=document.createElementNS('http://www.w3.org/2000/svg','svg'),p=document.createElementNS(s.namespaceURI,'path');
  s.setAttribute('viewBox','0 0 24 24');p.setAttribute('d',svg[n]||svg.about);s.append(p);return s;
}
function toast(msg){
  clearTimeout(popupTimer);const t=$('output');t.hidden=false;t.textContent=msg;popupTimer=setTimeout(()=>t.hidden=true,2350);
}
function report(){
  const renderer=q.get('#more')?.renderer;
  send('status',options.pixel?'Minecraft':!options.scope?'基础视图':renderer==='webgl'?'青音 · WebGL':'青音 · 轻量');
}
function attach(){
  if(paused)return;
  const {scope,quality,motion}=options;
  document.body.classList.toggle('still',!motion);
  applyDepth();
  if(!scope){q.destroy();report();return}
  q.configure({backdrop,theme:'dark',motionDemo:motion,reduceMotion:!motion,quality,glint:false,shine:.74,elasticity:.86,contentMotion:'subtle',ambient:false});
  q.button('#more',{radius:15,material:.17,clarity:.56,shine:.64,reflection:'crystal',thickness:1.18,refraction:1.25});
  if(scope===2){
    q.button('#list',{radius:24.5,material:.22,clarity:.48,reflection:'soft',thickness:.95,refraction:1.14,stretch:.46,elasticity:.5});
    if(opened)lens();
  }else{q.get('#list')?.destroy();q.get('#panel')?.destroy()}
  requestAnimationFrame(()=>requestAnimationFrame(report));
}
function lens(){
  if(options.scope!==2)return;
  q.surface(panel,{radius:37,smoothing:1,backdrop:panelBackdrop,interactive:false,material:.8,clarity:.1,reflection:'soft',shine:.72,thickness:.82,refraction:.72});
  panel.classList.toggle('fallback',options.quality==='light');
  q.refresh();requestAnimationFrame(()=>requestAnimationFrame(()=>{if(opened)panel.classList.toggle('fallback',q.get(panel)?.renderer!=='webgl')}));
}
function dismiss(instant=false){
  const old=opened;
  if(old){$('#'+old)?.setAttribute('aria-expanded','false');opened=''}
  const close=()=>{if(!panel.hidden)send('flyout','close');panel.hidden=true;observ.disconnect();q.get(panel)?.destroy();rows.replaceChildren()};
  if(instant||!options.motion||panel.hidden){if(anim){anim.onfinish=null;anim.cancel()}close();return}
  if(!old)return;
  const start=getComputedStyle(panel).transform,alpha=getComputedStyle(panel).opacity;
  anim?.cancel();panel.style.pointerEvents='none';
  anim=panel.animate([{transform:start,opacity:alpha},{opacity:0,transform:'scale(.955) translateY(-3px)'}],{duration:115,easing:'cubic-bezier(.45,0,.7,.6)'});
  anim.onfinish=()=>{if(!opened)close()};
}
function act(i){
  if(i.cmd==='skins'){show('more',true);return}
  dismiss();
  if(i.cmd==='theme')return send('theme',i.val);
  if(i.val)send('choose',i.val);
}
function show(id,skins=false){
  if(opened===id&&!skins)return dismiss();
  const m=state[id];if(!m?.items.length)return;
  const reversing=panel.classList.contains(id)&&!panel.hidden;
  const from=reversing?getComputedStyle(panel).transform:null,alpha=reversing?getComputedStyle(panel).opacity:0;
  dismiss(true);$('output').hidden=true;opened=id;panel.className=id;panel.hidden=false;panel.style.pointerEvents='auto';
  const trigger=$('#'+id);trigger.setAttribute('aria-expanded','true');
  const [x,y,w,ox]=({more:[176,70,188,'92%'],account:[36,70,252,'8%'],daily:[36,151,328,'20%'],list:[36,212,328,'88%']})[id];
  Object.assign(panel.style,{left:x+'px',top:y+'px',width:w+'px',transformOrigin:ox+' 0'});
  const group=el('div','items');
  group.style.maxHeight=(id==='list'?215:id==='account'?262:id==='daily'?215:238)+'px';
  {
    if(id==='list'&&m.items.length>6){
      const input=el('input');input.placeholder='搜索歌单';input.maxLength=60;input.setAttribute('aria-label','搜索歌单');
      input.oninput=()=>{for(const r of group.children)r.hidden=!r.textContent.toLowerCase().includes(input.value.trim().toLowerCase());group.scrollTop=0;q.refresh()};
      rows.append(input);group.style.maxHeight='172px';
    }
    const items=skins?[['auto','跟随启动器'],['glass','液态玻璃'],['pixel','Minecraft']].map(([val,text])=>
      ({text,cmd:'theme',val,selected:state.mode===val})):id==='more'?[...m.items,{text:'主题 · '+state.theme,cmd:'skins'}]:m.items;
    for(const i of items){
      if(i.divider){group.append(el('hr'));continue}
      if(i.group){rows.append(el('div','head',i.text));continue}
      const primary=id==='account' && i===m.items[0];
      const picture=primary||!!i.art;
      const r=el('button','row'+(picture?' art':'')+(i.selected?' selected':''));
      r.disabled=!!i.disabled||!i.cmd;
      if(i.disabled)r.classList.add('disabled');
      if(picture){
        const art=el('span','cover');art.dataset.wait=Array.from(i.text||'♪')[0];photo(art,i.art);r.append(art);
      }else r.append(icon(i.cmd==='theme'?'skins':i.cmd));
      const words=el('span','words');words.append(el('strong','',i.text));
      const detail=primary&&i.badge&&!activeTier()?'当前账号':i.detail;
      if(detail&&picture)words.append(el('small','',detail));r.append(words);
      if(primary&&i.badge){
        const member=el('span','membership');r.append(member);drawBadge(member);
      }else if(i.cmd==='key'&&i.badge)r.append(el('kbd','',i.badge));
      if(i.secondary){
        const secondary=el('button','row auxiliary',i.secondaryText);
        secondary.onclick=()=>act({val:i.secondary});
        const pair=el('div','paired');pair.append(r,secondary);
        r.onclick=()=>act(i);group.append(pair);continue;
      }
      if(i.selected){const c=icon('tick');c.classList.add('tick');r.append(c);r.setAttribute('aria-current','true')}
      r.onclick=()=>act(i);r.menuItem=i;group.append(r);
    }
  }
  rows.append(group);
  const hit=group.querySelector('.selected');
  if(hit&&group.scrollHeight>group.clientHeight)group.scrollTop=Math.max(0,hit.offsetTop-group.clientHeight*.47);
  send('flyout','open');
  lens();
  if(options.motion){
    anim=panel.animate([{opacity:alpha,transform:from||'translateY(-5px) scale(.908)'},{opacity:1,transform:'translateY(0) scale(1)'}],{duration:215,easing:'cubic-bezier(.16,1,.3,1)'});
    if(!reversing)[...group.children].filter(r=>!r.hidden&&r.offsetTop>=group.scrollTop-30).slice(0,6).forEach((r,n)=>r.animate([{opacity:.35,transform:'translateY(-3px)'},{opacity:1,transform:'none'}],{duration:145,delay:n*10,easing:'ease-out',fill:'backwards'}));
    anim.onfinish=()=>q.refresh();
  }
}
for(const id of ['account','more','daily','list']){
  const b=$('#'+id);b.onclick=()=>show(id);
  b.onkeydown=e=>{if(e.key==='ArrowDown'){e.preventDefault();if(!opened)show(id);panel.querySelector('input,button:enabled')?.focus()}};
}
document.addEventListener('pointerdown',e=>{if(!panel.contains(e.target)&&!e.target.closest('#card button'))dismiss()});
window.addEventListener('blur',()=>dismiss());
document.addEventListener('keydown',e=>{
  if(!opened)return;
  if(e.key==='Escape'){const b=$('#'+opened);dismiss();b.focus();e.preventDefault();return}
  if(e.key==='ArrowDown'||e.key==='ArrowUp'){
    const b=[...rows.querySelectorAll('input,button:enabled:not([hidden])')],pos=b.indexOf(document.activeElement);
    b[(pos+(e.key==='ArrowDown'?1:-1)+b.length)%b.length]?.focus();e.preventDefault();
  }
});
let badgeExpiry;
function activeTier(){
  if(!state||!['VIP','SVIP'].includes(state.tier))return '';
  if(state.expiry&&!(Date.parse(state.expiry)>Date.now()))return '';
  return state.tier;
}
function drawBadge(slot){
  const tier=activeTier(),key=state?.vip;
  // Always discard the previous identity before requesting the new image.
  slot.hidden=!tier;slot.dataset.tier=tier;slot.dataset.view='';slot.replaceChildren();
  slot.removeAttribute('aria-label');slot.removeAttribute('title');
  if(!tier)return;
  const label=tier==='SVIP'?'黑胶 SVIP':'黑胶 VIP';
  slot.setAttribute('role','img');slot.setAttribute('aria-label',label);slot.title=label;
  const text=el('span','tierText',tier);text.setAttribute('aria-hidden','true');
  slot.append(text);slot.dataset.view='text';
  if(!key)return;
  if(!assets.has(key)){ask(key);return}
  const img=new Image();img.alt=label;img.decoding='async';
  img.onload=()=>{
    if(!slot.isConnected||!slot.contains(text)||activeTier()!==tier||state?.vip!==key)return;
    if(img.naturalWidth<1||img.naturalHeight<1)return;
    slot.replaceChildren(img);slot.dataset.view='image';
  };
  img.src=assets.get(key);
}
function syncBadges(){
  document.querySelectorAll('.membership').forEach(drawBadge);
}
function refreshMembership(){
  clearTimeout(badgeExpiry);syncBadges();
  if(!state?.expiry)return;
  const remain=Date.parse(state.expiry)-Date.now();
  if(remain>0)badgeExpiry=setTimeout(refreshMembership,Math.min(2147483000,remain+15));
  else if(opened==='account')dismiss(true);
}
async function card(o){
  dismiss(true);
  if(!!o.live!==!!state?.live||o.reset)clearArt();
  const different=!state||o.cover!==state.cover||o.reset||!!o.live!==!!state.live;
  state=o;
  const account=o.account.items[0]||{};
  $('#name').textContent=account.text||'网易云音乐';$('#avatar').dataset.wait=Array.from(account.text||'♪')[0];photo($('#avatar'),account.art||(o.live?'':'profile'));
  refreshMembership();
  const title=$('#daily');title.textContent=o.daily.title;title.disabled=!o.daily.items.length;
  const list=$('#list');list.disabled=!o.list.items.length;
  $('#list small').textContent=o.list.title;$('#list strong').textContent=o.list.detail;
  const thumb=$('#thumb');if(o.list.art)thumb.dataset.wait='♪';else delete thumb.dataset.wait;photo(thumb,o.list.art);thumb.replaceChildren();if(!o.list.art)thumb.append(icon('default'));
  if(different)await paint(o.cover||'c');
  q.refresh();
  if(!painted)requestAnimationFrame(()=>requestAnimationFrame(()=>{painted=true;send('paint');report()}));
}
bridge.addEventListener('message',({data:o})=>{
  switch(o.type){
    case 'card':card(o);break;
    case 'pixelFont':new FontFace('BlockLocal','url(data:font/woff2;base64,'+o.data+')').load().then(f=>document.fonts.add(f)).catch(()=>{});break;
    case 'style':document.body.classList.toggle('pixel',!!o.pixel);dismiss(true);options=o;attach();break;

    case 'pause':case 'stop':paused=true;dismiss(true);fade?.cancel();q.destroy();break;
    case 'resume':paused=false;renderedDepth=null;attach();break;
    case 'bounds':if(opened){
      const items=rows.querySelector('.items');
      if(items&&panel.offsetHeight>o.height-10)items.style.maxHeight=Math.max(70,items.offsetHeight+o.height-10-panel.offsetHeight)+'px';
      panel.style.top=Math.max(0,Math.min(parseFloat(panel.style.top),o.height-panel.offsetHeight-10))+'px';q.refresh()
    }break;
    case 'art':received(o);break;
    case 'toast':toast(o.text);break;

    case 'dismiss':dismiss();break;
  }
});
send('ready');
