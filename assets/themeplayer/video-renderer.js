const ASSET_BASE = "https://theme-assets.local/";

export function resolveThemeVideoUrl(themeBase, path) {
  if (themeBase !== ASSET_BASE || typeof path !== "string" || !path ||
      /[\\:%?#\u0000-\u001f\u007f]/.test(path) || !/\.mp4$/i.test(path) ||
      path.split("/").some(part => !part || part === "." || part === "..")) {
    throw new Error("Invalid theme loading video path.");
  }
  return ASSET_BASE + path.split("/").map(encodeURIComponent).join("/");
}

// The browser presents decoded video directly. Music belongs to the host's
// independent MediaPlayer and must never restart when this element loops.
export function startVideoThemePlayback(canvas, themeBase, path, onFirstFrame, onError) {
  const source = resolveThemeVideoUrl(themeBase, path);
  const video = document.createElement("video");
  video.id = "loading-video";
  video.muted = video.defaultMuted = true;
  video.autoplay = video.loop = video.playsInline = true;
  video.preload = "auto";
  video.setAttribute("aria-hidden", "true");
  let stopped = false;
  let presented = false;
  let frame = 0;
  let frames = 0;
  let elapsed = -1;
  let playPending = false;
  let resumePending = false;
  const hasVideoFrames = typeof video.requestVideoFrameCallback === "function";

  function fail(error) {
    if (stopped) return;
    stop();
    onError(error instanceof Error ? error : new Error(String(error)));
  }

  function drawFrame(_now, metadata) {
    frame = 0;
    if (stopped || document.hidden) return;
    const time = metadata?.mediaTime ?? video.currentTime;
    if (video.readyState >= 2 && !video.seeking && (hasVideoFrames || !presented || time !== elapsed)) {
      frames += 1;
      elapsed = time;
      if (!presented) { presented = true; onFirstFrame(); }
    }
    schedule();
  }

  function schedule() {
    if (frame || stopped || document.hidden) return;
    frame = hasVideoFrames ? video.requestVideoFrameCallback(drawFrame) : requestAnimationFrame(drawFrame);
  }

  function cancelFrame() {
    if (!frame) return;
    if (hasVideoFrames) video.cancelVideoFrameCallback(frame);
    else cancelAnimationFrame(frame);
    frame = 0;
  }

  async function play() {
    if (stopped || document.hidden || playPending) return;
    playPending = true;
    try { await video.play(); }
    catch (error) {
      // Hiding/closing the surface can interrupt a pending play promise.
      if (!stopped && !document.hidden && error?.name !== "AbortError") fail(error);
    } finally {
      playPending = false;
      if (!stopped && !document.hidden) {
        schedule();
        if (resumePending) { resumePending = false; void play(); }
      }
    }
  }

  function onVisibilityChanged() {
    if (stopped) return;
    video.autoplay = !document.hidden;
    if (document.hidden) { resumePending = false; cancelFrame(); video.pause(); }
    else { resumePending = playPending; schedule(); void play(); }
  }
  function onMediaError() { fail(new Error(`Loading video failed (${video.error?.code ?? "unknown"}).`)); }
  function onLoadedData() { schedule(); }

  function stop() {
    if (stopped) return;
    stopped = true;
    cancelFrame();
    document.removeEventListener("visibilitychange", onVisibilityChanged);
    video.removeEventListener("error", onMediaError);
    video.removeEventListener("loadeddata", onLoadedData);
    video.pause();
    video.removeAttribute("src");
    video.load();
    video.remove();
    canvas.hidden = false;
  }
  stop.debugState = () => ({ frames, elapsed, sceneElapsed: elapsed });
  stop.nudge = () => { if (!stopped && !document.hidden) { schedule(); void play(); } };

  video.addEventListener("error", onMediaError);
  video.addEventListener("loadeddata", onLoadedData);
  document.addEventListener("visibilitychange", onVisibilityChanged);
  canvas.hidden = true;
  canvas.parentElement.insertBefore(video, canvas);
  video.autoplay = !document.hidden;
  video.src = source;
  schedule();
  if (!document.hidden) void play();
  return stop;
}
