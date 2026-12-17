import test from 'node:test';
import assert from 'node:assert/strict';
import { minecraftLoadingStatus, createLoadingIndicator } from '../../assets/themeplayer/loading-indicator.js';

test('Minecraft caption shows real percentage and localized host information', () => {
  assert.deepEqual(minecraftLoadingStatus({ information: '正在读取世界', percentage: 42 }), { caption: '(42%) 正在读取世界...', percentage: 42 });
  assert.equal(minecraftLoadingStatus({ information: 'Loading...', percentage: 0 }).caption, '(0%) Loading...');
  assert.equal(minecraftLoadingStatus({ information: '讀取中…', percentage: 100 }).caption, '(100%) 讀取中...');
  assert.equal(minecraftLoadingStatus({ information: 'ロード中', percentage: 42.4 }).percentage, 42.4);
});

test('unknown or invalid progress never fabricates a percentage', () => {
  for (const percentage of [null, undefined, NaN, Infinity, -1, 101, '42']) {
    assert.deepEqual(minecraftLoadingStatus({ information: 'Preparing', percentage }), { caption: 'Preparing...', percentage: null });
  }
});

test('Minecraft indicator switches determinate/unknown state without restarting media or cue clocks', () => {
  const oldDocument = globalThis.document;
  const styles = new Map(), attributes = new Map();
  const root = { dataset: {}, hidden: true, style: { setProperty: (name, value) => styles.set(name, value) } };
  const caption = { textContent: '' };
  const progress = { hidden: true, setAttribute: (name, value) => attributes.set(name, value), removeAttribute: name => attributes.delete(name) };
  const elements = { 'loading-indicator': root, 'loading-caption': caption, 'loading-spinner': {}, 'loading-progress': progress };
  globalThis.document = { hidden: false, getElementById: name => elements[name] };
  try {
    const indicator = createLoadingIndicator('minecraft', 'https://theme-assets.local/');
    assert.equal(progress.hidden, false);
    assert.equal(root.dataset.determinate, 'false');
    indicator.show();
    indicator.setStatus({ information: '准备游戏', percentage: 42, scale: 1 });
    assert.equal(caption.textContent, '(42%) 准备游戏...');
    assert.equal(root.dataset.determinate, 'true');
    assert.equal(styles.get('--loading-progress'), '0.42');
    assert.equal(attributes.get('aria-valuenow'), '42');
    indicator.setStatus({ information: '读取中', percentage: null });
    assert.equal(root.dataset.determinate, 'false');
    assert.equal(attributes.has('aria-valuenow'), false);
    assert.equal(caption.textContent, '读取中...');
    indicator.setSuspended(true);
    assert.equal(root.dataset.suspended, 'true');
    indicator.setSuspended(false);
    indicator.stop();
    assert.equal(root.dataset.stopped, 'true');
    indicator.setStatus({ information: 'Late', percentage: 99 });
    assert.equal(caption.textContent, '读取中...');
    assert.equal(indicator.debugState().hasCue, false);
  } finally {
    if (oldDocument === undefined) delete globalThis.document; else globalThis.document = oldDocument;
  }
});
