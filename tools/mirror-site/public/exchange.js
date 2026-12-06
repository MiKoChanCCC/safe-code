const card = document.querySelector('.exchange-card');
const scene = card.closest('.scene');
const reduced = matchMedia('(prefers-reduced-motion: reduce)');

// Keep each phrase intact for assistive technology while its visible letters move.
function letters(element) {
  const phrase = element.textContent;
  const transcript = document.createElement('span');
  transcript.className = 'exchange-transcript';
  transcript.textContent = phrase;
  const ink = document.createElement('span');
  ink.className = 'exchange-glyphs';
  ink.setAttribute('aria-hidden', 'true');
  for (const character of phrase) {
    const glyph = document.createElement('span');
    glyph.textContent = character;
    ink.append(glyph);
  }
  element.replaceChildren(transcript, ink);
  return [...ink.children];
}

function mountDialogue() {
  const reviews = [...card.querySelectorAll('.review-demo li')].map(row => ({
    row, message: row.querySelector('.review-message'), verdict: letters(row.querySelector('.verdict'))
  }));
  const turns = [...card.querySelectorAll('.exchange-turn')].map(turn => ({
    turn, original: letters(turn.querySelector('.original')), translated: letters(turn.querySelector('.translated'))
  }));
  const animations = [];
  let phase = 'idle';
  let inView = false;

  function cue(element, frames, delay, duration, easing = 'ease-out') {
    const animation = element.animate(frames, {delay, duration, easing, fill: 'both'});
    animation.pause();
    animation.currentTime = 0;
    animations.push(animation);
  }

  function prepare() {
    card.classList.add('has-playback');
    const arrive = [
      {opacity: 0, transform: 'translateX(-10px)'},
      {opacity: 1, transform: 'translateX(0)'}
    ];
    reviews.forEach(({row, message, verdict}, index) => {
      const start = index * 1650;
      cue(row, arrive, start, 320);
      cue(message, [
        {backgroundColor:'var(--wait-fill)', borderColor:'var(--wait-edge)', color:'var(--wait-ink)'},
        {backgroundColor:'var(--block-fill)', borderColor:'var(--block-edge)', color:'var(--block-ink)'}
      ], start + 720, 370);
      verdict.forEach((glyph, i) => cue(glyph, [
        {opacity:0, transform:'translateY(5px) scale(.8)'},
        {opacity:1, transform:'translateY(-2px) scale(1.08)', offset:.68},
        {opacity:1, transform:'none'}
      ], start + 920 + i * 115, 300));
    });

    let start = reviews.length * 1650;
    for (const {turn, original, translated} of turns) {
      cue(turn, [{opacity:0, transform:'translateY(7px)'}, {opacity:1, transform:'none'}], start, 300);
      const dissolve = start + 1650;
      // A short stagger breaks up the original before the translated letters arrive in order.
      original.forEach((glyph, i) => cue(glyph, [
        {opacity:1, filter:'blur(0px)'}, {opacity:0, filter:'blur(3px)'}
      ], dissolve + (i * 7 % 13) * 16, 300));
      const typing = dissolve + 550;
      const interval = turn.classList.contains('reply') ? 66 : 35;
      translated.forEach((glyph, i) => cue(glyph, [{opacity:0}, {opacity:1}], typing + i * interval, 70));
      start = typing + translated.length * interval + 800;
    }
  }

  function sync() {
    if (reduced.matches) {
      for (const animation of animations) animation.cancel();
      animations.length = 0;
      card.classList.remove('has-playback');
      phase = 'idle';
      return;
    }
    if (!animations.length) prepare();
    const active = inView && scene.getAttribute('aria-hidden') !== 'true';
    if (!active && phase !== 'idle') {
      for (const animation of animations) {
        animation.pause();
        animation.currentTime = 0;
      }
      phase = 'idle';
    } else if (active && document.hidden && phase === 'playing') {
      for (const animation of animations) {
        if (animation.playState === 'running') animation.pause();
      }
      phase = 'paused';
    } else if (active && !document.hidden && phase !== 'playing') {
      for (const animation of animations) {
        if (animation.playState === 'paused') animation.play();
      }
      phase = 'playing';
    }
  }

  new IntersectionObserver(([entry]) => {
    // Start once enough of the card is visible. Keep the timeline when only its bottom is on screen.
    if (!entry.isIntersecting) inView = false;
    else if (entry.intersectionRatio >= .25) inView = true;
    sync();
  }, {threshold:[0,.25]}).observe(card);
  new MutationObserver(sync).observe(scene, {attributes:true, attributeFilter:['aria-hidden']});
  reduced.addEventListener('change', sync);
  document.addEventListener('visibilitychange', sync);
  sync();
}

if (typeof card.animate === 'function' && 'IntersectionObserver' in window) mountDialogue();
