'use strict';

// Optional. Run SkinWebChecks --browser-fixture and this file in the same managed GTAVI_TMP task.
// Requires playwright-core on NODE_PATH and installed Chrome, or VI_TEST_CHROMIUM pointing at Chromium.
// A route handler fulfills every request. No launcher, account, real profile or network is involved.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require('playwright-core');

const sample = JSON.parse(fs.readFileSync(path.join(process.env.GTAVI_TMP, 'skin-web-fixture.json'), 'utf8'));
const origin = new URL(sample.url).origin;
const headers = Object.fromEntries(sample.headers.split('\r\n').map(line => {
  const index = line.indexOf(':');
  return [line.slice(0, index), line.slice(index + 1).trim()];
}));
const assets = new Map([
  ['/web/page.css', ['text/css', '#label{color:rgb(1,2,3)}']],
  ['/web/app.js', ['text/javascript', [
    "fetch('../data/词条.json').then(r=>r.json()).then(value=>{window.answer=value.answer;});",
    "window.effectLoaded = true;",
  ].join('\n')]],
  ['/data/词条.json', ['application/json', '{"answer":42}']],
  ['/images/a b.png', ['image/png', Buffer.from(
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVQYV2P4/58BAgMCAJ+d/YkAAAAASUVORK5CYII=', 'base64')]],
]);

// Exercise the actual shipped canvas. A context change must update its artwork without
// another request, a blank intermediate frame or replacing the DOM.
const coastRoot = path.resolve(__dirname, '../../docs/theme-examples/studio-coast/web');
const coast = new Map([
  ['/web/sky.css', ['text/css', fs.readFileSync(path.join(coastRoot, 'sky.css'))]],
  ['/web/canvas.js', ['text/javascript', fs.readFileSync(path.join(coastRoot, 'canvas.js'))]],
]);
async function verifyCoast(page) {
  await page.evaluate(() => {
    window.original = document.querySelector('canvas');
    window.atSun = fraction => Array.from(original.getContext('2d').getImageData(
      Math.floor(fraction * original.width), Math.floor(.607 * original.height), 1, 1).data);
    window.visit = (page, dark) => chrome.webview.dispatchEvent(new MessageEvent('message',
      { data: { type: 'launcher-skin-context', page, dark, fpsHint: page === "home" ? 30 : 12 } }));
  });
  assert.deepEqual(await page.evaluate(() => atSun(.72)), [255, 208, 165, 255]);
  await page.evaluate(() => { visit('workshop', true); visit('database.detail', true); visit('settings.personalization', true); });
  await page.waitForFunction(() => atSun(.87).join() === '255,208,165,255', null, { timeout: 3000 });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await page.evaluate(() => visit('database.overview', false));
  await page.waitForFunction(() => atSun(.68).join() === '255,253,241,255', null, { timeout: 3000 });
  await page.evaluate(() => visit('home', false));
  await page.waitForFunction(() => atSun(.72).join() === '255,253,241,255', null, { timeout: 3000 });
  assert.deepEqual(await page.evaluate(() => [original === document.querySelector('canvas'), received,
    launcherSkin.page, launcherSkin.dark, document.documentElement.hasAttribute('data-light')]),
    [true, ['ready'], 'home', false, true]);
}

async function runCase(browser, mode) {
  const files = mode === 'coast' ? coast : assets;
  const context = await browser.newContext({ serviceWorkers: 'block' });
  try {
    const page = await context.newPage();
    const protocol = await context.newCDPSession(page);
    await page.addInitScript(() => {
      window.received = [];
      window.chrome.webview = Object.assign(new EventTarget(), { postMessage: event => received.push(event) });
    });
    const requests = [];
    await page.route('**/*', route => {
      const url = new URL(route.request().url());
      const pathname = decodeURIComponent(url.pathname);
      requests.push(pathname);
      if (url.href === sample.url) {
        return route.fulfill({ headers: mode === 'no-sandbox' ? { 'Content-Type': 'text/html' } : headers,
          body: mode === 'coast' ? sample.coast : sample.html });
      }
      if (url.origin !== origin || !files.has(pathname)) return route.abort();
      const [contentType, body] = files.get(pathname);
      return route.fulfill({ headers: { 'Access-Control-Allow-Origin': '*' }, contentType, body });
    });
    await protocol.send('Network.enable');
    if (mode !== 'online') {
      await protocol.send('Network.emulateNetworkConditions', {
        offline: true, latency: 0, downloadThroughput: -1, uploadThroughput: -1,
      });
    }
    await page.goto(sample.url, { timeout: 15000 });
    await page.waitForFunction(() => received.length > 0, null, { timeout: 10000 });
    if (mode === 'coast') {
      await verifyCoast(page);
      assert.deepEqual(requests.sort(), ['/web/index.html', ...files.keys()].sort());
      return;
    }
    if (mode !== 'isolated') {
      assert.deepEqual(await page.evaluate(() => [received, typeof window.effectLoaded]), [['failed'], 'undefined']);
      assert.deepEqual(requests, ['/web/index.html']);
      return;
    }
    await page.waitForFunction(() => window.answer === 42, null, { timeout: 5000 });
    const state = await page.evaluate(() => {
      const label = document.getElementById('label');
      let storageDenied = false;
      try { void window.localStorage; } catch { storageDenied = true; }
      launcherSkin.navigate('launch');
      launcherSkin.navigate('workshop');
      launcherSkin.navigate('settings');
      return [navigator.onLine, self.origin, storageDenied, window.effectLoaded, label.textContent,
        getComputedStyle(label).color, document.querySelector('#canvas').getContext('2d').getImageData(0, 0, 1, 1).data[3],
        document.getElementById('pixel').naturalWidth, launcherSkin.dark, launcherSkin.page,
        ['RTCPeerConnection', 'WebSocket', 'Worker', 'WebTransport', 'open'].every(name => typeof self[name] === 'undefined'),
        received];
    });
    assert.deepEqual(state, [false, 'null', true, true, '调色', 'rgb(1, 2, 3)', 255, 1, true, 'home', true,
      ['ready', 'navigate:workshop']]);
    const updates = await page.evaluate(() => {
      const first = launcherSkin, canvas = document.querySelector('#canvas'), changes = [];
      addEventListener('launchercontextchange', e => changes.push([e.detail.page, e.detail.dark,
        Object.isFrozen(e.detail), launcherSkin.page, launcherSkin.dark, document.documentElement.style.colorScheme,
        e.detail.fpsHint, launcherSkin.fpsHint]));
      const change = (page, dark, type = 'launcher-skin-context', fpsHint = page === 'home' ? 30 : 12) =>
        window.chrome.webview.dispatchEvent(new MessageEvent('message', { data: {type, page, dark, fpsHint} }));
      change('home', true);
      change('database', 1);
      change('settings', true, 'reject');
      change('home', true, undefined, '0');
      change('home', true, undefined, 60);
      change('home', true, undefined, 0);
      change('home', true, undefined, 0);
      change('home', true);
      change('workshop.themes', false);
      change('workshop.themes', false);
      change('home', true);
      return [first === launcherSkin, Object.isFrozen(first), canvas === document.querySelector('#canvas'), changes, received];
    });
    assert.deepEqual(updates, [true, true, true, [
      ['home', true, true, 'home', true, 'dark', 0, 0],
      ['home', true, true, 'home', true, 'dark', 30, 30],
      ['workshop.themes', false, true, 'workshop.themes', false, 'light', 12, 12],
      ['home', true, true, 'home', true, 'dark', 30, 30],
    ], ['ready', 'navigate:workshop']]);
    assert.deepEqual(requests.sort(), ['/web/index.html', ...assets.keys()].sort());
  } finally {
    await context.close();
  }
}

(async () => {
  const browser = await chromium.launch({
    ...(process.env.VI_TEST_CHROMIUM ? { executablePath: process.env.VI_TEST_CHROMIUM } : { channel: 'chrome' }),
    chromiumSandbox: true,
    headless: true,
    args: ['--disable-background-networking', '--host-resolver-rules=MAP * ~NOTFOUND',
      '--force-webrtc-ip-handling-policy=disable_non_proxied_udp'],
  });
  try {
    for (const mode of ['isolated', 'coast', 'no-sandbox', 'online']) {
      await runCase(browser, mode);
      console.log('Skin browser check passed: ' + mode);
    }
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
