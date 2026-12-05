// All anchors are measured in stage pixels, independent of scroll transforms.
const set = document.querySelector('.paper-set');
const actor = set.querySelector('.performer');
const books = set.querySelector('.book-stack');
const gatewayCanvas = set.querySelector('.node-vps');
const wire = set.querySelector('.wire');
const line = wire.querySelector('line');
const packets = [...wire.querySelectorAll('circle')];
const reduce = matchMedia('(prefers-reduced-motion: reduce)');
const introScene = set.closest('.scene');
const phases = [
  ['desk','desk',700], ['desk','homeHand',750], ['homeHand','hand',250],
  ['hand','atGate',1200], ['atGate','core',680], ['core','core',400],
  ['encode','send',1500], ['model','model',650], ['receive','decode',1500],
  ['core','returnHand',750], ['returnHand','homeHand',1200], ['homeHand','desk',700],
  ['desk','desk',650]
];
const duration = phases.reduce((total,[,,ms])=>total+ms,0);
let layout, elapsed=0, lastTime=null, frame=0, visible=false;
const mix=(a,b,t)=>a+(b-a)*t;
function measure(){
  drawMachine(gatewayCanvas,0,0);
  const w=set.clientWidth, h=set.clientHeight;
  if(!w||!h)return;
  const monitor=set.querySelector('.monitor'), chip=set.querySelector('.chip');
  const size=actor.offsetHeight, ground=monitor.offsetTop+monitor.offsetHeight;
  const left=set.querySelector('.local').offsetLeft, gate=set.querySelector('.gate').offsetLeft, model=set.querySelector('.model').offsetLeft;
  const home=left+monitor.offsetWidth/2+size*.45+4;
  const stop=gate-gatewayCanvas.offsetWidth*.31-size*.44-3;
  const palmY=ground-size*.736-books.offsetHeight/2;
  const wireY=chip.offsetTop+chip.offsetHeight/2;
  layout={w,h,size,ground,home,stop,desk:[left,ground-monitor.offsetHeight*.59],
    hand:[home+size*.289,palmY],atGate:[stop+size*.289,palmY],
    core:[gate,wireY],model:[model,wireY],
    returnHand:[stop-size*.289,palmY],homeHand:[home-size*.289,palmY]};
  const {core,model:target}=layout;
  for(const [name,value] of Object.entries({x1:core[0],y1:core[1],x2:target[0],y2:target[1]}))line.setAttribute(name,value);
  for(const dot of packets) dot.setAttribute('cy',wireY);
  paint();
}
function paint(){
  if(!layout)return;
  let time=elapsed%duration, p=0;
  while(time>=phases[p][2] && p<phases.length-1){time-=phases[p][2];p++;}
  const [from,to,ms]=phases[p], u=time/ms, t=u*u*(3-2*u);
  const {w,h,size,home,stop,ground,core,model}=layout;
  const forward=from==='hand'&&to==='atGate', backward=from==='returnHand'&&to==='homeHand';
  const moving=forward||backward;
  const x=forward?mix(home,stop,t):backward?mix(stop,home,t):p>=4&&p<=9?stop:home;
  const bob=moving?Math.sin(Math.PI*u*8)**2 * -2:0;
  actor.style.transform='translate3d('+(x-actor.offsetWidth/2)+'px,'+(ground-size+bob)+'px,0)';
  // Receive on the screen-facing palm, then pivot with the books already in hand.
  const facing = p===2 ? mix(-1,1,t) : p<2 || p>=9 ? -1 : 1;
  actor.style.setProperty('--facing',facing);
  actor.toggleAttribute('data-waiting',p===0||p===12||p===1&&u<.94||p>=5&&p<=8||p===9&&u<.85||p===11&&u>.85);
  const outbound=from==='encode', inbound=from==='receive';
  const stream=outbound||inbound;
  const start=layout[from]||core,end=layout[to]||core;
  const bw=books.offsetWidth,bh=books.offsetHeight;
  const clamp=(v,max)=>Math.max(1,Math.min(max-1,v));
  const bx=clamp(mix(start[0],end[0],t)-bw/2,w-bw);
  const by=clamp(mix(start[1],end[1],t)-bh/2+bob,h-bh);
  books.style.transform='translate3d('+bx+'px,'+by+'px,0)';
  books.style.opacity=outbound?Math.max(0,1-u*6):inbound?Math.max(0,(u-.82)/.18):from==='model'?0:1;
  set.toggleAttribute('data-return-stream',inbound);
  packets.forEach((dot,index)=>{
    const travel=(u-index*.045)/.78;
    const fraction=Math.max(0,Math.min(1,travel));
    const pos=inbound?1-fraction:fraction;
    dot.setAttribute('cx',mix(core[0],model[0],pos));
    dot.style.opacity=stream&&travel>0&&travel<1?1-index*.12:0;
  });
}
function tick(now){
  elapsed+=lastTime===null?0:Math.min(now-lastTime,80);lastTime=now;
  paint();frame=requestAnimationFrame(tick);
}
function playback(){
  const run=visible&&!document.hidden&&!reduce.matches&&introScene.getAttribute('aria-hidden')!=='true';
  if(run&&!frame)frame=requestAnimationFrame(tick);
  if(!run){cancelAnimationFrame(frame);frame=0;lastTime=null;}
  if(reduce.matches){elapsed=0;paint();}
}
new ResizeObserver(measure).observe(set);
books.addEventListener('load',measure);
new IntersectionObserver(([entry])=>{visible=entry.isIntersecting;playback();}).observe(set);
new MutationObserver(playback).observe(introScene,{attributes:true,attributeFilter:['aria-hidden']});
reduce.addEventListener('change',playback);document.addEventListener('visibilitychange',playback);
measure();
