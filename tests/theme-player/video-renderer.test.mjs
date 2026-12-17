import test from 'node:test';
import assert from 'node:assert/strict';
import { resolveThemeVideoUrl, startVideoThemePlayback } from '../../assets/themeplayer/video-renderer.js';

const base = 'https://theme-assets.local/';

function harness({ fallback = false, hidden = false, playImplementation } = {}) {
  const old = { document: globalThis.document, requestAnimationFrame: globalThis.requestAnimationFrame, cancelAnimationFrame: globalThis.cancelAnimationFrame };
  let nextFrame = 1;
  const callbacks = new Map();
  const document = new EventTarget();
  document.hidden = hidden;
  const video = new EventTarget();
  Object.assign(video, {
    readyState: 0, currentTime: 0, seeking: false, plays: 0, pauses: 0, loads: 0,
    setAttribute() {}, removeAttribute(name) { delete this[name]; },
    play() { this.plays++; return playImplementation ? playImplementation(this.plays) : Promise.resolve(); }, pause() { this.pauses++; },
    load() { this.loads++; }, remove() { this.removed = true; },
  });
  const request = callback => { const id = nextFrame++; callbacks.set(id, callback); return id; };
  const cancel = id => callbacks.delete(id);
  if (!fallback) { video.requestVideoFrameCallback = request; video.cancelVideoFrameCallback = cancel; }
  const canvas = { hidden: false, parentElement: { insertBefore(element) { assert.equal(element, video); } } };
  document.createElement = name => { assert.equal(name, 'video'); return video; };
  globalThis.document = document;
  globalThis.requestAnimationFrame = request;
  globalThis.cancelAnimationFrame = cancel;
  const first = [], errors = [];
  const stop = startVideoThemePlayback(canvas, base, 'media/loading.mp4', () => first.push(true), error => errors.push(error));
  return {
    document, video, canvas, stop, first, errors, callbacks,
    frame(time) {
      const [id, callback] = callbacks.entries().next().value;
      callbacks.delete(id);
      video.currentTime = time;
      callback(1000, fallback ? undefined : { mediaTime: time });
    },
    restore() { stop(); for (const [key, value] of Object.entries(old)) { if (value === undefined) delete globalThis[key]; else globalThis[key] = value; } },
  };
}

test('local video URL safely preserves Unicode and spaces', () => {
  assert.equal(resolveThemeVideoUrl(base, 'media/我的 加载.MP4'), base + 'media/%E6%88%91%E7%9A%84%20%E5%8A%A0%E8%BD%BD.MP4');
});

test('video source cannot escape the fixed theme asset origin', () => {
  for (const path of ['../a.mp4', 'media/../a.mp4', '/a.mp4', '//evil/a.mp4', 'https://evil/a.mp4', 'file:///a.mp4', 'media\\a.mp4', 'media/%2e%2e/a.mp4', 'media/a.mp4?x', 'media/a.mp4#x', './a.mp4', 'media//a.mp4', 'media/a.js', 'a\u0000.mp4', '']) {
    assert.throws(() => resolveThemeVideoUrl(base, path), /Invalid/);
  }
  assert.throws(() => resolveThemeVideoUrl('https://evil/', 'a.mp4'), /Invalid/);
});

test('metadata alone cannot start music: only a presented video frame signals readiness', () => {
  const h = harness();
  try {
    assert.equal(h.video.muted, true);
    assert.equal(h.video.loop, true);
    h.video.dispatchEvent(new Event('loadedmetadata'));
    assert.equal(h.first.length, 0);
    h.video.readyState = 2;
    h.frame(0); h.frame(.04167);
    assert.equal(h.first.length, 1);
    assert.equal(h.stop.debugState().frames, 2);
  } finally { h.restore(); }
});

test('looping the picture keeps one readiness event and has no soundtrack element', () => {
  const h = harness();
  try {
    h.video.readyState = 4;
    h.frame(73.5); h.frame(0); h.frame(.04167);
    assert.equal(h.first.length, 1);
    assert.equal(h.stop.debugState().elapsed, .04167);
    assert.equal(h.stop.debugState().frames, 3);
  } finally { h.restore(); }
});

test('compatibility heartbeat only advances when the video image advances', () => {
  const h = harness({ fallback: true });
  try {
    h.frame(0);
    assert.equal(h.first.length, 0);
    h.video.readyState = 2;
    h.frame(0); h.frame(0); h.frame(0);
    assert.equal(h.first.length, 1);
    assert.equal(h.stop.debugState().frames, 1);
    h.video.seeking = true; h.frame(1);
    assert.equal(h.stop.debugState().frames, 1);
    h.video.seeking = false; h.frame(1);
    assert.equal(h.stop.debugState().frames, 2);
  } finally { h.restore(); }
});

test('hiding pauses the picture and restoring resumes without a new first frame', async () => {
  const h = harness();
  try {
    await Promise.resolve();
    h.video.readyState = 4; h.frame(12);
    h.document.hidden = true; h.document.dispatchEvent(new Event('visibilitychange'));
    assert.equal(h.callbacks.size, 0);
    assert.equal(h.video.pauses, 1);
    h.document.hidden = false; h.document.dispatchEvent(new Event('visibilitychange'));
    await Promise.resolve();
    assert.equal(h.video.currentTime, 12);
    assert.equal(h.video.plays, 2);
    h.frame(12.04);
    assert.equal(h.first.length, 1);
  } finally { h.restore(); }
});

test('initially hidden picture does not autoplay until restored', async () => {
  const h = harness({ hidden: true });
  try {
    assert.equal(h.video.autoplay, false);
    assert.equal(h.video.plays, 0);
    assert.equal(h.callbacks.size, 0);
    h.document.hidden = false; h.document.dispatchEvent(new Event('visibilitychange'));
    await Promise.resolve();
    assert.equal(h.video.plays, 1);
  } finally { h.restore(); }
});

test('stop before first frame releases media once and ignores late callbacks/errors', async () => {
  const h = harness();
  try {
    const late = [...h.callbacks.values()][0];
    h.stop(); h.stop();
    await Promise.resolve();
    h.video.readyState = 4; late(1000, { mediaTime: 1 });
    h.video.dispatchEvent(new Event('error'));
    h.document.dispatchEvent(new Event('visibilitychange'));
    assert.equal(h.video.loads, 1);
    assert.equal(h.video.removed, true);
    assert.equal(h.video.src, undefined);
    assert.equal(h.canvas.hidden, false);
    assert.equal(h.callbacks.size, 0);
    assert.equal(h.first.length, 0);
    assert.equal(h.errors.length, 0);
  } finally { h.restore(); }
});

test('decode error releases the failed video and reports a single fallback error', () => {
  const h = harness();
  try {
    h.video.error = { code: 3 };
    h.video.dispatchEvent(new Event('error')); h.video.dispatchEvent(new Event('error'));
    assert.equal(h.errors.length, 1);
    assert.match(h.errors[0].message, /failed \(3\)/);
    assert.equal(h.video.removed, true);
    assert.equal(h.first.length, 0);
  } finally { h.restore(); }
});

test('nudge resumes a paused element without rewinding it', async () => {
  const h = harness();
  try {
    await Promise.resolve();
    h.video.currentTime = 30;
    h.stop.nudge();
    await Promise.resolve();
    assert.equal(h.video.currentTime, 30);
    assert.equal(h.video.plays, 2);
    h.stop(); h.stop.nudge();
    assert.equal(h.video.plays, 2);
  } finally { h.restore(); }
});

test('play rejection enters the error path without waiting for a frame timeout', async () => {
  const h = harness({ playImplementation: () => Promise.reject(new Error('Unsupported codec')) });
  try {
    await Promise.resolve();
    assert.equal(h.errors.length, 1);
    assert.match(h.errors[0].message, /Unsupported codec/);
    assert.equal(h.video.removed, true);
    assert.equal(h.first.length, 0);
  } finally { h.restore(); }
});

test('restoring during an interrupted pending play retries after the promise settles', async () => {
  let rejectPlay;
  const pending = new Promise((_resolve, reject) => { rejectPlay = reject; });
  const h = harness({ playImplementation: count => count === 1 ? pending : Promise.resolve() });
  try {
    h.document.hidden = true; h.document.dispatchEvent(new Event('visibilitychange'));
    h.document.hidden = false; h.document.dispatchEvent(new Event('visibilitychange'));
    rejectPlay(Object.assign(new Error('Interrupted'), { name: 'AbortError' }));
    await Promise.resolve(); await Promise.resolve();
    assert.equal(h.video.plays, 2);
    assert.equal(h.errors.length, 0);
  } finally { h.restore(); }
});

test('late rejection after stop cannot report an error in the next run', async () => {
  let rejectPlay;
  const pending = new Promise((_resolve, reject) => { rejectPlay = reject; });
  const h = harness({ playImplementation: () => pending });
  try {
    h.stop(); rejectPlay(new Error('Late codec failure'));
    await Promise.resolve();
    assert.equal(h.errors.length, 0);
    assert.equal(h.video.loads, 1);
  } finally { h.restore(); }
});
