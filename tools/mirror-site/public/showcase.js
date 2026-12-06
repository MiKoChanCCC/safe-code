import {beats, flowPosition, ramp, renderWorkspace} from './workspace.js?v=details1';

const story=document.querySelector('.story');
const stage=story.querySelector('.stage');
const intro=stage.querySelector('.client-intro');
const workspace=stage.querySelector('.workspace');
const gateway=stage.querySelector('.gateway');
const introActions=intro.querySelector('.intro-actions');
const introHeading=intro.querySelector('.client-copy');
const gatewayCopy=gateway.querySelector('.copy');
const mast=document.querySelector('.mast');
const reduced=matchMedia('(prefers-reduced-motion: reduce)');
const desktop=matchMedia('(min-width:721px) and (min-height:600px) and (hover:hover) and (pointer:fine)');
story.style.setProperty('--scene-count',beats.review+1);

function updateMast() {
  const floating=mast.classList.contains('is-floating');
  const next=scrollY>(floating ? 12 : 48);
  if (next===floating) return;
  const focused=mast.contains(document.activeElement);
  mast.classList.toggle('is-floating',next);
  if (focused) mast.querySelector(next ? '.mast-github' : '.mast-community').focus({preventScroll:true});
}
function active(scene,visible) {
  const hidden=String(!visible);
  if (scene.getAttribute('aria-hidden')!==hidden) scene.setAttribute('aria-hidden',hidden);
}

let frame=0;
function paint() {
  frame=0;
  updateMast();
  const still=reduced.matches;
  const pinned=desktop.matches && !still && CSS.supports('height','100svh');
  document.body.classList.toggle('motion',pinned);
  document.body.classList.toggle('scrolly',!still);
  const time=pinned ? beats.review*Math.min(1,Math.max(0,scrollY/Math.max(1,story.offsetHeight-stage.offsetHeight))) :
    still ? beats.open : flowPosition(document.documentElement.clientHeight);
  const reveal=pinned ? ramp(time,0,.85) : 0;
  intro.style.setProperty('--reveal',reveal);
  intro.style.setProperty('--stage-alpha',pinned ? 1-ramp(time,0,.62) : 1);
  introHeading.style.opacity=1-reveal;
  introActions.inert=pinned && time>.15;
  intro.classList.toggle('seating',pinned && time>=beats.client);
  const review=renderWorkspace(time,pinned,still);
  gateway.style.setProperty('--review',review);
  gatewayCopy.style.opacity=pinned ? ramp(time,beats.shut,beats.shut+(beats.review-beats.shut)*.66) : 1;
  gateway.style.visibility=pinned && time<=beats.shut ? 'hidden' : 'visible';
  intro.style.visibility=pinned && time>=beats.stack ? 'hidden' : 'visible';
  if (pinned) {
    active(intro,time<beats.stack);
    active(workspace,time>=beats.stack && time<beats.shut);
    active(gateway,review>.55);
  } else {
    for (const scene of [intro,workspace,gateway]) scene.removeAttribute('aria-hidden');
  }
}
function schedule() {
  if (!frame) frame=requestAnimationFrame(paint);
}
window.addEventListener('scroll',schedule,{passive:true});
window.addEventListener('resize',schedule);
window.addEventListener('pageshow',schedule);
document.addEventListener('visibilitychange',schedule);
desktop.addEventListener('change',schedule);
reduced.addEventListener('change',schedule);
const resize=new ResizeObserver(schedule);
for (const el of stage.querySelectorAll('.client-seat,.workspace-stage,.rack-slot,.exchange-card')) resize.observe(el);
document.fonts.ready.then(schedule);
schedule();
