'use strict';
const $=s=>document.querySelector(s), bridge=window.chrome.webview;
const send=(type,arg='')=>bridge.postMessage({type,arg:String(arg),epoch:typeof state==='object'?state?.epoch||'':''});
addEventListener('error',e=>send('error',e.message+' @'+e.lineno));
addEventListener('unhandledrejection',e=>send('error',String(e.reason)));
const q=window.QyinGlass, scene=$('#scene'), assets=new Map();
const work=(w,h)=>Object.assign(document.createElement('canvas'),{width:w,height:h});
function ramp(c,w,h,...colors){
  const g=c.createLinearGradient(0,0,w,h);colors.forEach((a,i)=>g.addColorStop(i/(colors.length-1),a));return g;
}
function makePlaceholder(){
    const b=work(720,720),c=b.getContext('2d');
    c.fillStyle=ramp(c,340,720,'#061638','#116989','#51e4ce');c.fillRect(0,0,720,720);
    for(let n=0;n<160;n++){
      c.beginPath();c.moveTo(0,720);
      for(let x=-10;x<=740;x+=4)c.lineTo(x,245+n*2.6+56*Math.sin(x/152+n*.032)+55*Math.sin(x/275+1.4-n*.036)+6*Math.cos(x/41+n*.054));
      c.lineTo(740,720);c.fillStyle='rgba(1,18,55,.063)';c.fill();
      c.strokeStyle='rgba(150,243,255,'+(.06+.39*Math.pow(Math.cos(n*.118),8))+')';c.lineWidth=1.2;c.stroke();
    }
    assets.set('c',b.toDataURL());
}
makePlaceholder();
let artVersion=0,artId,fade,theme=[145,173,229];
const wanted=new Set();
function ask(key){
  if(!key||assets.has(key)||wanted.has(key)||!/^i\d+$/.test(key))return;
  wanted.add(key);send('art',key);
}
const observ=new IntersectionObserver(entries=>{for(const e of entries)if(e.isIntersecting)ask(e.target.dataset.art)});
function photo(el,key){
  if(!key)delete el.dataset.art;else el.dataset.art=key;
  el.style.backgroundImage=assets.has(key)?'url("'+assets.get(key)+'")':'';
  if(assets.has(key))delete el.dataset.wait;
  if(el.id)ask(key);else observ.observe(el);
}
function clearArt(){
  for(const k of assets.keys())if(k.startsWith('i'))assets.delete(k);
  wanted.clear();artId=null;
}
function received(o){
  assets.set(o.key,o.src);
  if(o.key===artId)paint(o.key,o.src);
  document.querySelectorAll('[data-art]').forEach(e=>{if(e.dataset.art===o.key)photo(e,o.key)});
  if(o.key===state?.vip)syncBadges();
}
async function paint(id,src){
  const serial=++artVersion;artId=id;
  if(!src)ask(id);
  const art=new Image();art.src=src||assets.get(id)||assets.get('c');
  try{await art.decode()}catch{if(src)send('error','封面无法解码');return}
  if(serial!==artVersion)return;
  const canvas=work(720,408),c=canvas.getContext('2d',{willReadFrequently:true});
  const scale=Math.max(720/art.width,408/art.height),w=art.width*scale,h=art.height*scale;
  c.drawImage(art,(720-w)/2,(408-h)/2,w,h);
  let pix=c.getImageData(0,0,720,408).data,avg=[0,0,0],wt=0,lum=0;
  for(let i=0;i<pix.length;i+=716){
    const a=Array.from(pix.subarray(i,i+3)),p=.05+(Math.max(...a)-Math.min(...a))/255;
    wt+=p;avg.forEach((v,j)=>avg[j]+=p*a[j]);lum+=p*(.23*a[0]+.67*a[1]+.1*a[2]);
  }
  theme=avg.map(v=>Math.round(81+v/wt*.63));const bright=lum/wt>145;
  document.documentElement.style.setProperty('--tint',theme.join(' '));
  const blurry=work(720,408),bc=blurry.getContext('2d');bc.filter='blur(14px)';bc.drawImage(canvas,-20,-11,760,430);
  const mask=bc.createLinearGradient(0,235,0,414);mask.addColorStop(0,'transparent');mask.addColorStop(.46,'#0003');mask.addColorStop(1,'#000b');
  bc.globalCompositeOperation='destination-in';bc.fillStyle=mask;bc.fillRect(0,0,720,408);c.drawImage(blurry,0,0);
  const g=c.createLinearGradient(0,0,0,408);
  for(const [f,a] of [[0,bright?.46:.18],[.3,0],[.42,0],[.65,bright?.56:.23],[1,bright?.73:.57]])g.addColorStop(f,'rgba(6,11,24,'+a+')');
  c.fillStyle=g;c.fillRect(0,0,720,408);
  const shadow=c.createRadialGradient(43,255,0,43,255,405);shadow.addColorStop(0,'#050b1d45');shadow.addColorStop(1,'#04071600');
  c.fillStyle=shadow;c.fillRect(0,0,720,408);
  originalCover=canvas;
  renderedDepth=null;
  applyDepth(true);
}
// Re-use Qyin's existing context. A style or artwork change incurs one extra GL draw.
let originalCover=null,renderedDepth=null,edgePasses=0;
const edgeLayer=work(1,1);
function edgeDepth(){return options.scope===2?Number(options.depth??2):0}
function compose(surface,depth){
  const ctx=surface.getContext('2d');
  ctx.globalCompositeOperation='copy';ctx.drawImage(originalCover,0,0);
  ctx.globalCompositeOperation='source-over';
  if(options.pixel){
    const tile=document.createElement('canvas');tile.width=180;tile.height=102;
    tile.getContext('2d').drawImage(originalCover,0,0,180,102);
    ctx.save();ctx.imageSmoothingEnabled=false;ctx.drawImage(tile,0,0,surface.width,surface.height);ctx.restore();return 'pixel';
  }
  if(!depth)return 'off';
  if(options.quality==='light')return 'layered';
  const r=smoothCorners?57:32;
  const cfg={quality:'high',material:.24,frost:1,opacity:1,clarity:1,
    thickness:depth===1?4.4:7.4,shine:depth===1?.63:.96,refraction:1,
    reflection:'soft',smoothing:smoothCorners?1:0,backgroundColor:'#171a1e',
    backdrop(c){c.drawImage(originalCover,0,0,360,204)}};
  const success=q.optics.draw(edgeLayer,{left:0,top:0,width:360,height:204},
     {kind:'cover',w:360,h:204,sx:1,sy:1,lx:0,ly:0,pulse:0,a:0,cfg,radii:[r,r,r,r]});
  if(!success)return 'layered';
  ctx.drawImage(edgeLayer,0,0);edgePasses++;return 'webgl';
}
function applyDepth(transition=false){
  if(!originalCover||paused)return;
  const depth=edgeDepth(),key=String(!!options.pixel)+'-'+depth+'-'+(options.quality==='light');
  if(renderedDepth===key)return;
  renderedDepth=key;
  const card=$('#card');card.dataset.depth=String(depth);
  fade?.cancel();
  if(transition&&scene.dataset.loaded&&options.motion&&!paused){
    const prior=work(720,408);prior.getContext('2d').drawImage(scene,0,0);
    prior.style.cssText='position:absolute;inset:0;width:100%;height:100%;border-radius:inherit;pointer-events:none';
    scene.after(prior);fade=prior.animate([{opacity:1},{opacity:0}],{duration:305,easing:'cubic-bezier(.2,.75,.25,1)'});
    fade.oncancel=fade.onfinish=()=>prior.remove();
  }
  card.dataset.edge=compose(scene,depth);scene.dataset.loaded='1';q.refresh();
}
// With a 16px equal inset and 15px circle radius the optical corner centre is (31,31).
// r*(1-2^(-1/4)) = 31*(1-2^(-1/2)) keeps the diagonal clearance unchanged.
const smoothCorners=CSS.supports('corner-shape','squircle');
function contour4(w,h,r){
  const path=new Path2D();
  for(let k=0;k<4;k++){
    const x=(k===0||k===3)?r:w-r,y=k<2?r:h-r;
    for(let i=0;i<=64;i++){
      const a=Math.PI*(1+k/2+i/128),dx=Math.cos(a),dy=Math.sin(a);
      const d=r/Math.pow(dx**4+dy**4,.25);
      path.lineTo(x+dx*d,y+dy*d);
    }
  }
  path.closePath();return path;
}
const cardMask=contour4(360,204,57);
function backdrop(ctx,r){
  ctx.fillStyle='#171b22';ctx.fillRect(r.left,r.top,r.width,r.height);
  const a=scene.getBoundingClientRect();ctx.save();ctx.translate(a.left,a.top);ctx.scale(a.width/360,a.height/204);
  if(smoothCorners)ctx.clip(cardMask);else{ctx.beginPath();ctx.roundRect(0,0,360,204,32);ctx.clip()}
  ctx.drawImage(scene,0,0,360,204);ctx.restore();
}
function panelBackdrop(ctx,r){
  backdrop(ctx,r);const a=theme.map(n=>Math.round(n*.215));
  ctx.fillStyle=ramp(ctx,300,340,'rgba('+a.join(',')+',.81)','rgba(17,21,35,.85)');
  ctx.fillRect(r.left,r.top,r.width,r.height);
}
