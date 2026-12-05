// Orthographic projection lets the same chassis open into four component trays.
const machinePlane = {xx:.89, xy:.32, yx:-.82, yy:.40, base:114, halfEdge:123, thickness:26, lidInset:222};

function bladeHeight(layer, opening) {
  const delay=Math.max(0,layer-1)*.14;
  const landed=Math.max(0,Math.min(1,(1-opening-delay)/.72));
  return layer*36 + (1-landed)*layer*36;
}

function machineScale(width, height) {
  return Math.min(width / 680, height / 560);
}

function drawMachine(canvas, opening, centerOffsetX = -4) {
  const rect = {width:canvas.clientWidth, height:canvas.clientHeight};
  if (!rect.width || !rect.height) return;
  const ratio = Math.min(window.devicePixelRatio || 1, 2);
  const width = Math.round(rect.width * ratio);
  const height = Math.round(rect.height * ratio);
  if (canvas.width !== width || canvas.height !== height) {
    canvas.width = width;
    canvas.height = height;
  }
  const ctx = canvas.getContext('2d');
  const scale = machineScale(width, height);
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  ctx.clearRect(0, 0, width, height);
  ctx.translate(width / 2, height / 2);
  ctx.scale(scale, scale);
  const originX = centerOffsetX;
  const {xx,xy,yx,yy,base:originY} = machinePlane;
  function point(x, y, z) {
    return [originX + x * xx + y * yx, originY + x * xy + y * yy - z];
  }
  function path(points, fill, stroke, weight = 1, closed = true) {
    ctx.beginPath();
    points.forEach(([x,y], index) => index ? ctx.lineTo(x,y) : ctx.moveTo(x,y));
    if (closed) ctx.closePath();
    if (fill) { ctx.fillStyle = fill; ctx.fill(); }
    if (stroke) { ctx.lineWidth = weight; ctx.strokeStyle = stroke; ctx.stroke(); }
  }
  function line(a, b, color, weight=1) { path([a,b], null, color, weight, false); }
  function grad(x1,y1,x2,y2,stops) {
    const g = ctx.createLinearGradient(x1,y1,x2,y2);
    stops.forEach(([n,c]) => g.addColorStop(n,c));
    return g;
  }
  function ellipse(x,y,rx,ry,color,weight) {
    ctx.beginPath();ctx.ellipse(x,y,rx,ry,0,0,Math.PI*2);
    if (weight) {ctx.lineWidth=weight;ctx.strokeStyle=color;ctx.stroke();}
    else {ctx.fillStyle=color;ctx.fill();}
  }
  const halo = ctx.createRadialGradient(0,0,8,0,0,322);
  halo.addColorStop(0,'#71689b24');halo.addColorStop(1,'#71689b00');
  ctx.fillStyle=halo;ctx.fillRect(-350,-280,700,560);
  const hoopY=originY+18;
  for (const radius of [225,267,301]) ellipse(originX,hoopY,radius,radius*.28,'#c3b6ff1e',.85);
  for (let i=0;i<80;i++) {
    const a=i*Math.PI/40, r=301, length=i%5===0?6:2.5;
    line([originX+Math.cos(a)*r,hoopY+Math.sin(a)*r*.28],
         [originX+Math.cos(a)*(r+length),hoopY+Math.sin(a)*(r+length)*.28],'#a296c349',.9);
  }
  ctx.save();ctx.translate(originX,hoopY);ctx.scale(1,.28);
  const shadow=ctx.createRadialGradient(0,0,20,0,0,242);shadow.addColorStop(0,'#010106ee');shadow.addColorStop(1,'#01010600');
  ellipse(0,0,242,242,shadow);ctx.restore();
  const edge=machinePlane.halfEdge,cut=8;
  const outline=[[-edge+cut,-edge],[edge-cut,-edge],[edge,-edge+cut],[edge,edge-cut],[edge-cut,edge],[-edge+cut,edge],[-edge,edge-cut],[-edge,-edge+cut]];
  function tray(z, top, layer) {
    const cap=outline.map(([x,y])=>point(x,y,top));
    for(const k of [2,3,4,5]) {
      const next=(k+1)%8, a=outline[k], b=outline[next];
      const colors=k===4?[[0,'#24232f'],[.45,'#494855'],[.79,'#252530'],[1,'#5f5f70']]:
        [[0,'#a3a2b6'],[.07,'#737384'],[.52,'#32313f'],[1,'#161623']];
      const face=[cap[k],cap[next],point(...b,z),point(...a,z)];
      path(face,grad(Math.min(cap[k][0],cap[next][0]),0,Math.max(cap[k][0],cap[next][0])+1,0,colors),'#090912',1.1);
      line(point(...a,z+1.5),point(...b,z+1.5),'#c1bbd14d',1);
    }
    const sheen=grad(-190,-200,135,90,[[0,'#f1eef8'],[.18,'#a1a0b1'],[.38,'#555667'],[.56,'#777887'],[.76,'#30303e'],[1,'#666374']]);
    path(cap,sheen,'#b3b1c2',1);
    for(const i of [2,3,4,5]) line(cap[i],cap[(i+1)%8],i===4?'#e0ddeb':'#9b99a9',1.65);
    // Recessed cooling fins on the right-hand face.
    for(let y=-99;y<101;y+=5) {
      line(point(edge,y,z+5),point(edge,y,top-5),'#0c0c15',2);
      line(point(edge,y+1.6,z+5),point(edge,y+1.6,top-5),'#a5a0b64f',.9);
    }
    // Machined slots, two countersunk fasteners and a light strip on the front.
    for(let x=-91;x<-18;x+=6) line(point(x,edge,z+7),point(x+3,edge,top-6),'#14141f',2);
    for(const x of [-112,110]) {
      const [sx,sy]=point(x,edge,z+11);
      ellipse(sx,sy,2.2,2.4,'#101018');line([sx-1,sy+.3],[sx+1,sy-.3],'#777281',.75);
    }
    const start=point(29,edge,top-9), end=point(88,edge,top-9);
    line(start,end,'#15151e',4);line(start,end,layer===3?'#e1c5ff':'#a699dc',1.4);
    const led=point(97,edge,top-9);ellipse(...led,1.9,1.7,layer===3?'#edcda3':'#d3b4ff');
    if(layer===3) {
      // All lid markings are engraved in the same plane as the top.
      ctx.save();const [px,py]=point(0,0,top+.6);ctx.transform(xx,xy,yx,yy,px,py);
      ctx.strokeStyle='#d6d4e383';ctx.lineWidth=1.2;
      ctx.beginPath();
      if (ctx.roundRect) ctx.roundRect(-111,-111,222,222,8);
      else ctx.rect(-111,-111,222,222);
      ctx.stroke();
      for (let n=0;n<34;n++) {
        const y=-97+n*5.9;ctx.strokeStyle=n%3?'#ffffff0c':'#1b1c3022';
        ctx.beginPath();ctx.moveTo(-99,y);ctx.lineTo(99,y);ctx.stroke();
      }
      ctx.fillStyle='#232432';ctx.font='650 30px Helvetica, Arial, sans-serif';ctx.fillText('SafeCode',-76,4);
      ctx.font='13px monospace';ctx.fillText('VPS',-73,29);
      for(const [x,y] of [[-99,-99],[-99,99],[99,-99],[99,99]]) {
        ellipse(x,y,3.2,3.2,'#454551');line([x-1.7,y],[x+1.7,y],'#b1afbb',1);
      }
      ctx.restore();
    }
  }
  // The bottom blade stays on its base while the three above it land in order.
  let previousZ=0;
  for(let layer=0;layer<4;layer++) {
    const z=bladeHeight(layer,opening);
    if(layer>0) {
      const below=previousZ+27;
      ctx.save();ctx.shadowColor='#b08dff';ctx.shadowBlur=10*scale;
      for(const [a,b] of [[[edge,-edge+8],[edge,edge-8]],[[edge-8,edge],[-edge+8,edge]]])
        line(point(...a,below+2),point(...b,below+2),layer===3?'#d5aaff':'#aa95f4',2.2);
      ctx.restore();
    }
    tray(z,z+machinePlane.thickness,layer);
    previousZ=z;
  }
}
