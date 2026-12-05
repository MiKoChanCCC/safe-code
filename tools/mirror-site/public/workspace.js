// All handoffs use the same scroll coordinate. Going back up retraces the same poses.
export const beats = {
  client:1, dock:1.28, stack:1.35, seated:1.52, open:1.76,
  close:2.23, shut:2.76, review:3.40
};
export function ramp(value, from, to) {
  const t = Math.max(0, Math.min(1, (value-from)/(to-from)));
  return t*t*(3-2*t);
}
const mix = (a,b,t) => a+(b-a)*t;
const middle = rect => ({x:rect.left+rect.width/2, y:rect.top+rect.height/2});

const seat = document.querySelector('.client-seat');
const client = seat.querySelector('.client-window');
const board = document.querySelector('.workspace-stage');
const rack = board.querySelector('.rack-slot');
const canvas = rack.querySelector('canvas');
const corners = [...board.querySelectorAll('.ws-slot')].map(slot => ({slot, card:slot.firstElementChild}));
const exchange = document.querySelector('.exchange');
const narrow = matchMedia('(max-width:720px)');
let lastDrawing = '';

const profiles = [
  ['workspace','dev-vps','中国 · 上海','简体中文'],
  ['user','tokyo-dev','日本 · 东京','日本語'],
  ['alice','seoul-lab','韩国 · 首尔','한국어'],
  ['dev','la-studio','美国 · 洛杉矶','English']
];
const fields = [...board.querySelectorAll('.ws-values dd')];
let profileTimer;

function setDetailsPlaying(playing) {
  if (playing === board.classList.contains('details-playing')) return;
  board.classList.toggle('details-playing',playing);
  clearTimeout(profileTimer);
  let profile = 0;
  let characters = 0;
  let deleting = false;

  function type() {
    if (document.hidden) {setDetailsPlaying(false);return}
    const values = profiles[profile];
    const longest = Math.max(...values.map(value => value.length));
    characters += deleting ? -1 : 1;
    fields.forEach((field,i) => {
      const length = deleting ? values[i].length - (longest - characters) : characters;
      field.textContent = values[i].slice(0,Math.max(0,length));
    });
    let delay = deleting ? 65 : 94;
    if (characters === longest) {
      deleting = true;
      delay = 1500;
    } else if (characters === 0) {
      profile = (profile + 1) % profiles.length;
      deleting = false;
      delay = 120;
    }
    profileTimer = setTimeout(type,delay);
  }

  fields.forEach((field,i) => {field.textContent = profiles[0][i]});
  if (playing) {
    characters = Math.max(...profiles[0].map(value => value.length));
    deleting = true;
    profileTimer = setTimeout(type,1500);
  }
}

function draw(opening) {
  const key = [canvas.clientWidth,canvas.clientHeight,devicePixelRatio,opening.toFixed(4)].join('/');
  if (lastDrawing === key) return;
  drawMachine(canvas,opening,0);
  lastDrawing=key;
  rack.classList.add('rack-ready');
}

// Map native-flow landmarks to the same beats as the sticky desktop composition.
export function flowPosition(height) {
  const bounds=board.getBoundingClientRect();
  const openAt=bounds.top+scrollY-height*.12;
  const closeAt=Math.max(openAt+height*.19,bounds.bottom+scrollY-height*.77);
  const dockAt=openAt-height*.27;
  const startAt=Math.min(middle(seat.getBoundingClientRect()).y+scrollY-height*.34,dockAt-height*.24);
  const stops=[
    [startAt,beats.client],[dockAt,beats.dock],[dockAt+height*.045,beats.stack],
    [openAt-height*.13,beats.seated],[openAt,beats.open],[closeAt,beats.close],
    [closeAt+height*.35,beats.shut],[closeAt+height*.72,beats.review]
  ];
  if (scrollY <= startAt) return 0;
  for (let i=1;i<stops.length;i++) {
    const [end,beat]=stops[i];
    if (scrollY <= end) {
      const [start,prev]=stops[i-1];
      return mix(prev,beat,(scrollY-start)/(end-start));
    }
  }
  return beats.review;
}

// Project the actual DOM window onto the machined inset on the lid. The two basis
// vectors and the top blade's height also drive canvas drawing in machine.js.
function dockClient(fold, lid, scale, seatRect) {
  if (fold===0) {client.style.removeProperty('--landing');return}
  const center=middle(seatRect);
  const {xx,xy,yx,yy,lidInset}=machinePlane;
  const ax=mix(0,Math.atan2(xy,xx),fold);
  const ay=mix(Math.PI/2,Math.atan2(yy,yx),fold);
  const sx=mix(1,Math.hypot(xx,xy)*lidInset*scale/seatRect.width,fold);
  const sy=mix(1,Math.hypot(yx,yy)*lidInset*scale/seatRect.height,fold);
  const x=(lid.x-center.x)*fold;
  const y=(lid.y-center.y)*fold - Math.sin(Math.PI*fold)*Math.min(45,seatRect.height*.08);
  client.style.setProperty('--landing','matrix('+[Math.cos(ax)*sx,Math.sin(ax)*sx,Math.cos(ay)*sy,Math.sin(ay)*sy,x,y].join(',')+')');
}

export function renderWorkspace(time, pinned, still) {
  const h=document.documentElement.clientHeight;
  const seatRect=seat.getBoundingClientRect();
  const core=middle(rack.getBoundingClientRect());
  const slots=corners.map(({slot})=>slot.getBoundingClientRect());
  const unfold=ramp(time,beats.seated,beats.open);
  const retract=ramp(time,beats.close,beats.shut);
  const recede=ramp(time,beats.shut,mix(beats.shut,beats.review,.625));
  const fold=ramp(time,beats.client,beats.dock);
  const opening=still ? 0 : 1-ramp(time,beats.stack,beats.seated);
  const zoom=still ? 1 : (mix(1.28,1,unfold)+recede*.16);
  const viewCenter=h*.51;
  let y=core.y;
  if (!pinned && !still) {
    y=mix(viewCenter,core.y,unfold);
    y=mix(y,viewCenter,retract);
    if (narrow.matches) y=mix(y,h*.25,recede);
  }
  const alpha=still ? 1 : ramp(fold,.03,.74)*(1-.83*recede);
  const scale=machineScale(canvas.clientWidth,canvas.clientHeight)*zoom;
  const lid={x:core.x,y:y+(machinePlane.base-bladeHeight(3,opening)-machinePlane.thickness)*scale};
  const spread=still ? 1 : unfold*(1-retract);

  setDetailsPlaying(!still && !document.hidden && spread>.78);
  rack.style.setProperty('--rack-y',(y-core.y)+'px');
  rack.style.setProperty('--rack-k',zoom);
  rack.style.setProperty('--rack-alpha',alpha);
  rack.style.setProperty('--caption',spread);
  if (alpha>0 || still) draw(opening);
  dockClient(still ? 0 : fold,lid,scale,seatRect);
  client.style.opacity=still ? 1 : 1-ramp(time,beats.dock,beats.stack);

  const vertical=narrow.matches;
  corners.forEach(({slot,card},i)=>{
    const bounds=slots[i], center=middle(bounds);
    const side=i%2 ? 1 : -1, tier=i<2 ? -1 : 1;
    // Each card returns to a different deck along the same route it came out on.
    const fx=side<0 ? -70 : machinePlane.halfEdge;
    const fy=side<0 ? machinePlane.halfEdge : -70;
    const depth=bladeHeight(3-i,opening)+14;
    const port={
      x:core.x+(fx*machinePlane.xx+fy*machinePlane.yx)*scale,
      y:y+(machinePlane.base+fx*machinePlane.xy+fy*machinePlane.yy-depth)*scale
    };
    const k=mix(.075,1,spread);
    card.style.transform='translate('+(port.x-center.x)*(1-spread)+'px,'+(port.y-center.y)*(1-spread)+'px) scale('+k+')';
    card.style.opacity=ramp(spread,.015,.42);
    const x=vertical ? center.x : side<0 ? bounds.right : bounds.left;
    const endY=vertical ? tier<0 ? bounds.bottom : bounds.top : center.y;
    const dx=port.x-x, dy=port.y-endY;
    slot.style.setProperty('--line-x',(x-bounds.left)+'px');
    slot.style.setProperty('--line-y',(endY-bounds.top)+'px');
    slot.style.setProperty('--line-size',Math.hypot(dx,dy)+'px');
    slot.style.setProperty('--line-angle',Math.atan2(dy,dx)+'rad');
    slot.style.setProperty('--reach',ramp(spread,.55,1));
  });
  const review=still ? 1 : ramp(time,beats.shut,beats.review);
  exchange.style.setProperty('--review-y',((1-review)*h*(pinned ? .88 : .22))+'px');
  return review;
}
