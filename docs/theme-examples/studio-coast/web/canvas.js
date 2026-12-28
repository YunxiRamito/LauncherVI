// All artwork is drawn locally. A page switch changes the position of the light.
(() => {
  'use strict';
  const api = window.launcherSkin;
  const lightPosition = page => ({ home: .72, database: .68, workshop: .85, settings: .87 })[page?.split('.')[0]] ?? .72;
  let dark = api?.dark ?? matchMedia('(prefers-color-scheme: dark)').matches;
  let sun = lightPosition(api?.page), startSun = sun, targetSun = sun, started = 0;
  const canvas = document.querySelector('canvas');
  const ctx = canvas.getContext('2d', { alpha: false });
  const motion = matchMedia('(prefers-reduced-motion: reduce)');
  document.documentElement.toggleAttribute('data-light', !dark);
  const still = document.createElement('canvas');
  const glow = document.createElement('canvas');
  let w, h, frame = 0, lastTick = -Infinity, skyDirty = true;

  function paintSky() {
    const dpr = Math.min(devicePixelRatio, 1.5, 2400 / innerWidth);
    w = canvas.width = Math.max(1, Math.round(innerWidth * dpr));
    h = canvas.height = Math.max(1, Math.round(innerHeight * dpr));
    const sky = ctx.createLinearGradient(0, 0, 0, h);
    const tones = dark ? ['#17172f', '#39254b', '#88495f', '#352445', '#181631']
                       : ['#fff1df', '#ffe7d1', '#ffd7b5', '#eedcd6', '#ffede0'];
    [0, .40, .66, .70, 1].forEach((stop, i) => sky.addColorStop(stop, tones[i]));
    ctx.fillStyle = sky;
    ctx.fillRect(0, 0, w, h);
    // Cut-paper headlands. Keep contrast low beneath labels.
    const land = dark ? ['#603856', '#412949', '#2e2240'] : ['#ecc7b7', '#e4c2b8', '#ddbbb5'];
    for (let i = 0; i < land.length; i++) {
      const horizon = h * (.68 + i * .012);
      const reach = w * (.66 - .12 * i);
      ctx.fillStyle = land[i];
      ctx.beginPath();
      ctx.moveTo(0, horizon);
      ctx.lineTo(0, horizon - h * (.17 - .02 * i));
      ctx.bezierCurveTo(.06 * w, horizon - .18 * h, reach * .6, horizon - h * .012, reach, horizon);
      ctx.closePath();
      ctx.fill();
      ctx.beginPath();
      ctx.moveTo(w, horizon);
      ctx.lineTo(w, horizon - .073 * h);
      ctx.quadraticCurveTo(.95 * w, horizon - .082 * h, w * (.8 + i * .05), horizon);
      ctx.fill();
    }
    still.width = w;
    still.height = h;
    still.getContext('2d').drawImage(canvas, 0, 0);
    // Reuse the sky and the light during a page transition, including rapid reversals.
    glow.width = glow.height = Math.max(1, Math.ceil(h * .76));
    const light = glow.getContext('2d');
    const r = glow.width / 2;
    const halo = light.createRadialGradient(r, r, 0, r, r, r);
    halo.addColorStop(0, dark ? '#ff995882' : '#ffbc7a9a');
    halo.addColorStop(1, '#ffbd8200');
    light.fillStyle = halo;
    light.fillRect(0, 0, glow.width, glow.height);
    light.beginPath();
    light.arc(r, r, h * .041, 0, 2 * Math.PI);
    light.fillStyle = dark ? '#ffd0a5' : '#fffdf1';
    light.fill();
    skyDirty = true;
    refresh();
  }

  function draw(time) {
    if (!motion.matches && !document.hidden) frame = requestAnimationFrame(draw);
    if (time - lastTick < 1000 / (sun === targetSun ? 24 : 60) - 1) return;
    lastTick = time;
    const start = Math.floor(.68 * h);
    if (skyDirty || sun !== targetSun) {
      const t = motion.matches ? 1 : Math.max(0, Math.min(1, (time - started) / 360));
      sun = t === 1 ? targetSun : targetSun + (startSun - targetSun) * (1 - t) ** 3;
      ctx.drawImage(still, 0, 0);
      ctx.save();
      ctx.beginPath();
      ctx.rect(0, 0, w, start);
      ctx.clip();
      ctx.drawImage(glow, sun * w - glow.width / 2, h * .607 - glow.height / 2);
      ctx.restore();
      skyDirty = false;
    } else {
      ctx.drawImage(still, 0, start, w, h - start, 0, start, w, h - start);
    }
    ctx.fillStyle = dark ? '#ffe5b6' : '#fffaff';
    for (let i = 0; i < 46; i++) {
      const k = i / 46;
      const phase = time * .0007 + i * 17.13;
      const x = sun * w + h * (.02 + .08 * k) * Math.sin(phase);
      const y = h * (.682 + .24 * k);
      const length = h * (.008 + .044 * k) * (1 + .6 * Math.cos(2 * phase));
      ctx.globalAlpha = (dark ? .36 : .73) * (1 - k);
      ctx.fillRect(x - length * .5, y, length, Math.max(1, .0014 * h));
    }
    ctx.globalAlpha = 1;
  }

  function refresh() {
    cancelAnimationFrame(frame);
    lastTick = -Infinity;
    if (!document.hidden) draw(motion.matches ? 0 : performance.now());
  }
  addEventListener('launchercontextchange', () => {
    const next = lightPosition(api.page);
    if (next !== targetSun) {
      startSun = sun;
      targetSun = next;
      started = performance.now();
    }
    if (dark !== api.dark) {
      dark = api.dark;
      document.documentElement.toggleAttribute('data-light', !dark);
      paintSky();
    } else if (motion.matches) {
      refresh();
    }
  });
  addEventListener('resize', paintSky);
  document.addEventListener('visibilitychange', refresh);
  motion.addEventListener('change', refresh);
  paintSky();
})();
