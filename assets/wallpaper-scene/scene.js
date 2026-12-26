const global = globalThis;

function params() {
  return new URLSearchParams(location.search);
}

function postHost(payload) {
  try {
    global.chrome?.webview?.postMessage(payload);
  } catch {
    /* ignore */
  }
}

addEventListener('error', (event) => {
  const msg = event?.message || String(event?.error || 'script-error');
  postHost({ type: 'wallpaper-error', message: `uncaught: ${msg}`.slice(0, 300) });
});

addEventListener('unhandledrejection', (event) => {
  const reason = event?.reason;
  const msg = reason && reason.message ? reason.message : String(reason || 'unhandled-rejection');
  postHost({ type: 'wallpaper-error', message: `rejection: ${msg}`.slice(0, 300) });
});

function webSource(entryUrl) {
  return {
    key: entryUrl,
    async project() {
      return { type: 'web', file: 'index.html', title: 'web' };
    },
    async scenePkg() {
      return null;
    },
    async webEntry() {
      return { url: entryUrl };
    },
    async mediaEntry() {
      return null;
    },
  };
}

async function main() {
  const query = params();
  const base = query.get('base') || '';
  const type = (query.get('type') || 'scene').toLowerCase();
  const fit = query.get('fit') || 'cover';
  const fps = Math.max(5, Math.min(60, Number(query.get('fps')) || 30));
  const dprParam = Number(query.get('dpr'));
  const dpr = Number.isFinite(dprParam) && dprParam > 0
    ? Math.max(0.5, Math.min(2, dprParam))
    : Math.max(1, Math.min(2, window.devicePixelRatio || 1));
  const localAssets = query.get('localAssets') || '0';
  const entry = query.get('entry') || '';

  const engine = global.WebWallGL;
  if (!engine || !base) {
    postHost({ type: 'wallpaper-error', message: !engine ? 'no-engine' : 'no-base' });
    return;
  }

  const host = document.getElementById('wp');
  const options = {
    fit,
    fps,
    volume: 0,
    renderDpr: dpr,
    videoTexScale: 1,
    autoplay: true,
    mountTimeoutMs: 45000,
    onDiagnostic: (event, level) => {
      const msg = typeof event === 'string'
        ? event
        : (event && event.message ? String(event.message) : String(event || ''));
      if (msg) postHost({ type: 'wallpaper-diag', level: String(level || 'info'), message: msg.slice(0, 300) });
    },
  };
  if (localAssets !== '0') options.localAssets = localAssets === '1' ? 'lazy' : localAssets;

  let instance = null;
  try {
    instance = engine.createScene(host, options);
    const source = entry ? webSource(entry) : engine.httpSource(base);
    await instance.load(source);
    postHost({ type: 'wallpaper-ready', mode: type, dpr });
  } catch (error) {
    const message = error && error.message ? error.message : String(error);
    postHost({ type: 'wallpaper-error', message: message.slice(0, 300) });
    return;
  }

  global.__scene = {
    pause() {
      try { instance?.pause(); } catch {}
    },
    resume() {
      try { instance?.resume(); } catch {}
    },
    setFit(next) {
      try { instance?.setFit(next || 'cover'); } catch {}
    },
    setFps(next) {
      try { instance?.setFps(Math.max(5, Math.min(60, Number(next) || 30))); } catch {}
    },
    setVolume(next) {
      try { instance?.setVolume(Math.max(0, Math.min(1, Number(next) || 0))); } catch {}
    },
    setFrosted(on) {
      try { host?.classList.toggle('frosted', Boolean(on)); } catch {}
    },
    destroy() {
      try { instance?.destroy(); } catch {}
      instance = null;
    },
  };

  document.addEventListener('contextmenu', (event) => event.preventDefault());
  addEventListener('pagehide', () => {
    try { instance?.destroy(); } catch {}
  });
}

main().catch((error) => {
  postHost({ type: 'wallpaper-error', message: String(error && error.message ? error.message : error).slice(0, 300) });
});
