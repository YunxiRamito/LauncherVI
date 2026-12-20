// Run from the launcher checkout through the workspace runner. Requires local
// official .vitheme packages, pwsh, playwright-core (tested with 1.65.1) and Chrome.
// If playwright-core is installed separately, set NODE_PATH to its node_modules directory.
// node tools/New-ThemePreviews.cjs [themes.json] [output-directory]
// The ignored JPEGs are optional build inputs, never automatically uploaded.
'use strict';

const fs = require('node:fs');
const path = require('node:path');
const { createHash } = require('node:crypto');
const { execFileSync } = require('node:child_process');
const { chromium } = require('playwright-core');

const root = path.resolve(__dirname, '..');
const packages = path.join(root, 'themepack');
const player = path.join(root, 'assets', 'themeplayer');
const output = path.resolve(process.argv[3] || path.join(packages, 'previews'));
const temp = process.env.GTAVI_TMP;
const modules = {
  iv: ['iv-renderer.js', 'startIvThemePlayback'],
  v: ['v-renderer.js', 'startVThemePlayback'],
  'v-legacy': ['v-renderer.js', 'startVThemePlayback'],
  ol: ['edition-renderers.js', 'startEditionThemePlayback'],
  'v-new': ['edition-renderers.js', 'startEditionThemePlayback'],
  vi: ['vi-renderer.js', 'startViThemePlayback'],
};

async function render(browser, pack, folder) {
  const [module, method] = modules[pack.gameVariant];
  const page = await browser.newPage({ viewport: { width: 768, height: 432 }, serviceWorkers: 'block' });
  try {
    // Serve only the trusted renderer and this pack's media, with no network listener.
    await page.route('**/*', route => {
      const u = new URL(route.request().url());
      if (u.origin === 'https://theme-preview.local') {
        if (u.pathname === '/') return route.fulfill({ contentType: 'text/html',
          body: '<style>body{margin:0}canvas{width:100vw;height:100vh}</style><canvas></canvas>' });
        if (u.pathname === '/' + module)
          return route.fulfill({ path: path.join(player, module), contentType: 'text/javascript' });
      }
      if (u.origin === 'https://theme-assets.local' && u.pathname.startsWith('/media/')) {
        const file = path.resolve(folder, '.' + decodeURIComponent(u.pathname));
        if (file.startsWith(path.join(folder, 'media') + path.sep) && fs.existsSync(file))
          return route.fulfill({ path: file, headers: { 'Access-Control-Allow-Origin': '*' } });
      }
      return route.abort();
    });
    await page.goto('https://theme-preview.local/');
    await page.evaluate(async ({ module, method, variant }) => {
      // Drive the actual scene renderer at a reproducible position after the fade.
      // There is no loading indicator or text overlay on the cover.
      let nextFrame;
      window.requestAnimationFrame = callback => { nextFrame = callback; return 1; };
      window.cancelAnimationFrame = () => { nextFrame = null; };
      window.chrome.webview = { postMessage: event => {
        if (event.type === 'error') window.previewError = event.message;
      } };
      const renderer = await import('/' + module);
      const args = [document.querySelector('canvas'), 'https://theme-assets.local/', 'game'];
      if (module === 'edition-renderers.js') args.push(variant);
      window.stopPreview = renderer[method](...args, () => {});
      window.ready = () => Boolean(nextFrame || window.previewError);
      window.step = async timestamp => {
        if (window.previewError) throw new Error(window.previewError);
        const frame = nextFrame;
        nextFrame = null;
        await frame(timestamp);
      };
    }, { module, method, variant: pack.gameVariant });
    await page.waitForFunction(() => window.ready(), null, { polling: 50, timeout: 20000 });
    // VI's opening shutters are still visible at five seconds. The two V
    // renderers deliberately inset their stage on black, so frame it more tightly.
    const hold = { vi: 11000, v: 8000, 'v-legacy': 5000 }[pack.gameVariant] || 5000;
    if (pack.gameVariant === 'v' || pack.gameVariant === 'v-legacy') {
      await page.evaluate(scale => {
        document.querySelector('canvas').style.transform = 'scale(' + scale + ')';
      }, pack.gameVariant === 'v' ? 1.25 : 1.14);
    }
    await page.evaluate(async duration => {
      for (let t = 0; t <= duration; t += 200) await window.step(t);
    }, hold);
    const bytes = await page.screenshot({ type: 'jpeg', quality: 87 });
    if (bytes.length < 8000 || bytes.length > 512 * 1024) throw new Error('Check the rendered frame for ' + pack.id);
    return bytes;
  } finally { await page.close(); }
}

async function main() {
  if (!temp) throw new Error('Run through the workspace runner with GTAVI_TMP.');
  const catalog = process.argv[2] ? JSON.parse(fs.readFileSync(process.argv[2], 'utf8').replace(/^\uFEFF/, ''))
    : await fetch('https://dl.ramirinko.top/theme-packs/themes.json').then(response => response.json());
  const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--disable-background-networking'] });
  const covers = new Map();
  try {
    for (const [variant] of Object.entries(modules)) {
      const id = variant + '-classic';
      const item = catalog.packs.find(p => p.id === id && p.gameVariant === variant);
      if (!item || !/^[a-zA-Z0-9_-]+$/.test(item.version)) throw new Error('Missing official entry for ' + id);
      const archive = fs.readdirSync(packages).find(file => file.endsWith('.vitheme') &&
        fs.statSync(path.join(packages, file)).size === item.sizeBytes &&
        createHash('sha256').update(fs.readFileSync(path.join(packages, file))).digest('hex') === item.sha256);
      if (!archive) throw new Error('Missing matching archive for ' + id);
      const folder = fs.mkdtempSync(path.join(temp, id + '-'));
      execFileSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command',
        '[IO.Compression.ZipFile]::ExtractToDirectory($env:PREVIEW_SOURCE,$env:PREVIEW_FOLDER)'],
        { env: { ...process.env, PREVIEW_SOURCE: path.join(packages, archive), PREVIEW_FOLDER: folder } });
      if (JSON.parse(fs.readFileSync(path.join(folder, 'theme.json'), 'utf8').replace(/^\uFEFF/, '')).id !== id)
        throw new Error('Package ID differs from catalog: ' + id);
      const bytes = await render(browser, item, folder);
      covers.set(id + '.' + item.version + '.jpg', bytes);
      console.log(id, bytes.length);
    }
  } finally { await browser.close(); }
  fs.mkdirSync(output, { recursive: true });
  for (const [name, bytes] of covers) fs.writeFileSync(path.join(output, name), bytes);
}
main().catch(error => { console.error(error); process.exitCode = 1; });
