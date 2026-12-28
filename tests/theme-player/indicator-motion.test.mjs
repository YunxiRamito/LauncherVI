import test from 'node:test';
import assert from 'node:assert/strict';
import { createLoadingIndicator } from '../../assets/themeplayer/loading-indicator.js';

test('reduced motion paints a static cue without a frame loop and survives suspend / resume', (t) => {
  const original = new Map(['document', 'requestAnimationFrame', 'cancelAnimationFrame', 'matchMedia']
    .map(key => [key, globalThis[key]]));
  t.after(() => {
    for (const [key, value] of original) {
      if (value === undefined) delete globalThis[key];
      else globalThis[key] = value;
    }
  });

  const spinner = { style: {}, replaceChildren() {}, classList: { add() {} } };
  const root = { hidden: true, dataset: {}, style: { setProperty() {} } };
  const nodes = { 'loading-indicator': root, 'loading-caption': {}, 'loading-spinner': spinner };
  globalThis.document = { hidden: false, getElementById: id => nodes[id] };
  const media = new EventTarget();
  media.matches = true;
  globalThis.matchMedia = () => media;
  let handle = 0;
  const frames = new Map();
  globalThis.requestAnimationFrame = cb => { frames.set(++handle, cb); return handle; };
  globalThis.cancelAnimationFrame = id => frames.delete(id);

  const hud = createLoadingIndicator('v-new', 'https://theme-assets.local/');
  hud.setMatrixCue({}, { matrices: [[1, 0, 0, 1], [0, 1, -1, 0]], fps: 24 });
  hud.show();
  assert.equal(spinner.style.transform, 'matrix(1,0,0,1,0,0)');
  assert.equal(hud.debugState().suspended, true);
  assert.equal(frames.size, 0);
  media.matches = false;
  media.dispatchEvent(new Event('change'));
  assert.equal(frames.size, 1);
  hud.setSuspended(true);
  assert.equal(frames.size, 0);
  hud.setSuspended(false);
  assert.equal(frames.size, 1);
  media.matches = true;
  media.dispatchEvent(new Event('change'));
  assert.equal(frames.size, 0);
  hud.stop();
  media.matches = false;
  media.dispatchEvent(new Event('change'));
  hud.setSuspended(false);
  assert.equal(root.dataset.stopped, 'true');
  assert.equal(root.dataset.suspended, 'true');
  assert.equal(frames.size, 0);
});
