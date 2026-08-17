// QFlash Embedded SWF Player Module for QQPlayer
(function () {
  'use strict';

  function postMsg(obj) {
    if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
      window.chrome.webview.postMessage(typeof obj === 'string' ? obj : JSON.stringify(obj));
    }
  }

  window.onerror = function (msg, url, line, col, err) {
    postMsg({ type: 'error', message: `JS Error: ${msg} (${url}:${line}:${col}) ${err && err.stack ? err.stack : ''}` });
  };
  window.onunhandledrejection = function (e) {
    postMsg({ type: 'error', message: `Unhandled Promise: ${e.reason ? (e.reason.message || e.reason) : e}` });
  };

  window.RufflePlayer = window.RufflePlayer || {};
  window.RufflePlayer.config = {
    autoplay: "on",
    letterbox: "on",
    logLevel: "Error",
    showSwfDownload: false,
    splashScreen: false,
    contextMenu: "off",
    unmuteOverlay: "hidden",
  };

  // ====== SWF Parsing & Demuxing ======
  function u16(u8, i) { return u8[i] | (u8[i + 1] << 8); }
  function u32(u8, i) { return (u8[i] | (u8[i + 1] << 8) | (u8[i + 2] << 16) | (u8[i + 3] << 24)) >>> 0; }

  function swfSig(u8) {
    if (u8.length < 3) return '';
    return String.fromCharCode(u8[0], u8[1], u8[2]);
  }

  async function toUncompressedSwf(bytes) {
    const u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
    if (u8.length < 8) throw new Error('无效的 SWF 文件: 长度不足 8 字节');
    const sig = swfSig(u8);
    if (sig === 'FWS') return u8;
    if (sig !== 'CWS') throw new Error('不支持的 SWF 格式: ' + sig);

    if (typeof DecompressionStream === 'undefined') throw new Error('内核不支持解压 CWS (DecompressionStream 未定义)');
    try {
      const ds = new DecompressionStream('deflate');
      const stream = new Blob([u8.subarray(8)]).stream().pipeThrough(ds);
      const body = new Uint8Array(await new Response(stream).arrayBuffer());
      const out = new Uint8Array(8 + body.length);
      out.set(u8.subarray(0, 8), 0);
      out[0] = 0x46; // FWS
      out.set(body, 8);
      const len = out.length;
      out[4] = len & 0xff; out[5] = (len >> 8) & 0xff; out[6] = (len >> 16) & 0xff; out[7] = (len >> 24) & 0xff;
      return out;
    } catch (e) {
      throw new Error('CWS 解压失败: ' + (e && e.message ? e.message : String(e)));
    }
  }

  function parseSwf(u8) {
    let pos = 8;
    const nbits = u8[pos] >> 3;
    const rectBytes = Math.ceil((5 + 4 * nbits) / 8);
    pos += rectBytes;
    const fps = u16(u8, pos) / 256;
    const frames = u16(u8, pos + 2);
    const headerEnd = pos + 4;
    const tags = [];
    pos = headerEnd;
    while (pos + 1 < u8.length) {
      const tagStart = pos;
      const codeAndLen = u16(u8, pos);
      pos += 2;
      const tc = codeAndLen >> 6;
      let tl = codeAndLen & 0x3f;
      if (tl === 0x3f) {
        if (pos + 3 >= u8.length) break;
        tl = u32(u8, pos);
        pos += 4;
      }
      const bodyStart = pos;
      pos += tl;
      if (pos > u8.length) break;
      tags.push({ tc, tl, tagStart, bodyStart, end: pos });
      if (tc === 0) break;
    }
    return { u8, headerEnd, fps, frames, tags };
  }

  function concatSwf(header, chunks, frameCount) {
    let total = header.length;
    for (let i = 0; i < chunks.length; i++) total += chunks[i].length;
    const out = new Uint8Array(total);
    out.set(header, 0);
    let o = header.length;
    for (let i = 0; i < chunks.length; i++) { out.set(chunks[i], o); o += chunks[i].length; }
    out[0] = 0x46; out[1] = 0x57; out[2] = 0x53;
    out[4] = total & 0xff; out[5] = (total >> 8) & 0xff;
    out[6] = (total >> 16) & 0xff; out[7] = (total >> 24) & 0xff;
    out[header.length - 2] = frameCount & 0xff;
    out[header.length - 1] = (frameCount >> 8) & 0xff;
    return out;
  }

  function isMp3Sync(u8, i) {
    return i + 1 < u8.length && u8[i] === 0xff && (u8[i + 1] & 0xe0) === 0xe0;
  }

  function mp3SampleRate(h1, h2) {
    const ver = (h1 >> 3) & 3;
    const idx = (h2 >> 2) & 3;
    const table = { 3: [44100, 48000, 32000], 2: [22050, 24000, 16000], 0: [11025, 12000, 8000] };
    return (table[ver] || table[0])[idx] || 11025;
  }

  function extractMp3(parsed) {
    const parts = [];
    for (const tag of parsed.tags) {
      if (tag.tc !== 19) continue;
      const body = parsed.u8.subarray(tag.bodyStart, tag.end);
      if (body.length >= 6 && isMp3Sync(body, 4)) parts.push(body.subarray(4));
      else if (body.length >= 2 && isMp3Sync(body, 0)) parts.push(body);
    }
    if (!parts.length) return null;
    let n = 0;
    for (let i = 0; i < parts.length; i++) n += parts[i].length;
    const out = new Uint8Array(n);
    let o = 0;
    for (let i = 0; i < parts.length; i++) { out.set(parts[i], o); o += parts[i].length; }
    return out;
  }

  function sanitizeMp3Stream(parsed) {
    const out = parsed.u8.slice();
    const ssh = parsed.tags.find(t => t.tc === 18 || t.tc === 45);
    const ssb = parsed.tags.find(t => t.tc === 19);
    if (ssh && ssb && ssb.tl >= 6 && isMp3Sync(out, ssb.bodyStart + 4)) {
      const hz = mp3SampleRate(out[ssb.bodyStart + 5], out[ssb.bodyStart + 6]);
      const stereo = ((out[ssb.bodyStart + 7] >> 6) & 3) === 3 ? 0 : 1;
      let swfRate = 1;
      if (hz >= 33000) swfRate = 3;
      else if (hz >= 16500) swfRate = 2;
      else if (hz >= 8000) swfRate = 1;
      out[ssh.bodyStart] = (swfRate << 6) | (1 << 5) | (stereo << 4) | 2;
      out[ssh.bodyStart + 1] = (swfRate << 6) | (1 << 5) | (stereo << 4);
      if (ssh.tl >= 6) { out[ssh.bodyStart + 4] = 0; out[ssh.bodyStart + 5] = 0; }
    }
    for (const tag of parsed.tags) {
      if (tag.tc === 19 && tag.tl >= 4) {
        out[tag.bodyStart + 2] = 0;
        out[tag.bodyStart + 3] = 0;
      }
    }
    return out;
  }

  function dropSoundTags(parsed) {
    const header = parsed.u8.subarray(0, parsed.headerEnd);
    const chunks = [];
    let kept = 0;
    for (const tag of parsed.tags) {
      if (tag.tc === 18 || tag.tc === 19 || tag.tc === 45) continue;
      chunks.push(parsed.u8.subarray(tag.tagStart, tag.end));
      if (tag.tc === 1) kept++;
    }
    return parseSwf(concatSwf(header, chunks, kept));
  }

  function buildSeekSwf(parsed, startFrame) {
    startFrame = Math.max(0, Math.min(startFrame, parsed.frames));
    if (startFrame <= 0) return parsed.u8;
    const header = parsed.u8.subarray(0, parsed.headerEnd);
    const chunks = [];
    let frame = 0;
    let kept = 0;
    for (const tag of parsed.tags) {
      if (frame < startFrame && tag.tc === 1) { frame++; continue; }
      chunks.push(parsed.u8.subarray(tag.tagStart, tag.end));
      if (tag.tc === 1) kept++;
    }
    return concatSwf(header, chunks, kept);
  }

  function normalizeAudioBuffer(buffer, targetPeak) {
    let peak = 0;
    for (let c = 0; c < buffer.numberOfChannels; c++) {
      const d = buffer.getChannelData(c);
      for (let i = 0; i < d.length; i++) {
        const a = Math.abs(d[i]);
        if (a > peak) peak = a;
      }
    }
    if (peak < 1e-6 || peak >= targetPeak) return 1;
    const g = targetPeak / peak;
    for (let c = 0; c < buffer.numberOfChannels; c++) {
      const d = buffer.getChannelData(c);
      for (let i = 0; i < d.length; i++) d[i] *= g;
    }
    return g;
  }

  let currentVolumeGain = 1.0;

  const AudioCtl = {
    ctx: null, buffer: null, gain: null, source: null, html: null,
    mode: 'none', startCtxTime: 0, startOffset: 0, playing: false, url: null,

    async initFromMp3(mp3U8) {
      this.destroy();
      const copy = mp3U8.slice();
      try {
        const AC = window.AudioContext || window.webkitAudioContext;
        this.ctx = new AC();
        this.gain = this.ctx.createGain();
        this.gain.connect(this.ctx.destination);
        this.gain.gain.value = currentVolumeGain;
        this.buffer = await this.ctx.decodeAudioData(copy.buffer);
        normalizeAudioBuffer(this.buffer, 0.89);
        this.mode = 'buffer';
        return true;
      } catch (e1) {
        try {
          if (this.ctx) { try { this.ctx.close(); } catch (e) {} this.ctx = null; }
          this.url = URL.createObjectURL(new Blob([mp3U8], { type: 'audio/mpeg' }));
          const a = new Audio(this.url);
          a.preload = 'auto';
          await new Promise((res, rej) => {
            const t = setTimeout(res, 2500);
            a.oncanplaythrough = () => { clearTimeout(t); res(); };
            a.onerror = () => { clearTimeout(t); rej(new Error('html audio fallback failed')); };
            a.load();
          });
          const AC = window.AudioContext || window.webkitAudioContext;
          this.ctx = new AC();
          this.gain = this.ctx.createGain();
          this.gain.connect(this.ctx.destination);
          this.gain.gain.value = currentVolumeGain * 3;
          const src = this.ctx.createMediaElementSource(a);
          src.connect(this.gain);
          this.html = a;
          this.mode = 'html';
          a.volume = 1;
          return true;
        } catch (e2) {
          this.mode = 'none';
          return false;
        }
      }
    },

    currentTime() {
      if (this.mode === 'buffer') {
        if (this.playing && this.ctx) return this.startOffset + (this.ctx.currentTime - this.startCtxTime);
        return this.startOffset;
      }
      if (this.mode === 'html' && this.html) return this.html.currentTime || 0;
      return 0;
    },

    duration() {
      if (this.mode === 'buffer' && this.buffer) return this.buffer.duration;
      if (this.mode === 'html' && this.html && isFinite(this.html.duration)) return this.html.duration;
      return 0;
    },

    async play(atSec) {
      if (atSec != null) this.startOffset = Math.max(0, atSec);
      if (this.mode === 'buffer') {
        if (this.ctx.state === 'suspended') await this.ctx.resume();
        this.stopSource();
        const src = this.ctx.createBufferSource();
        src.buffer = this.buffer;
        src.connect(this.gain);
        const dur = this.buffer.duration;
        const off = Math.min(this.startOffset, Math.max(0, dur - 0.05));
        src.start(0, off);
        this.source = src;
        this.startCtxTime = this.ctx.currentTime;
        this.startOffset = off;
        this.playing = true;
      } else if (this.mode === 'html') {
        this.html.currentTime = this.startOffset;
        this.html.volume = 1;
        await this.html.play();
        this.playing = true;
      }
    },

    pause() {
      if (this.mode === 'buffer') {
        this.startOffset = this.currentTime();
        this.stopSource();
        this.playing = false;
      } else if (this.mode === 'html' && this.html) {
        this.startOffset = this.html.currentTime;
        this.html.pause();
        this.playing = false;
      }
    },

    stopSource() {
      if (!this.source) return;
      try { this.source.stop(); } catch (e) {}
      try { this.source.disconnect(); } catch (e) {}
      this.source = null;
    },

    setVolume(v) {
      currentVolumeGain = v;
      if (this.gain) this.gain.gain.value = this.mode === 'html' ? v * 3 : v;
      else if (this.html) this.html.volume = Math.min(1, v);
    },

    destroy() {
      this.pause();
      if (this.html) { this.html.removeAttribute('src'); this.html.load(); this.html = null; }
      if (this.url) { URL.revokeObjectURL(this.url); this.url = null; }
      if (this.ctx) { try { this.ctx.close(); } catch (e) {} this.ctx = null; }
      this.buffer = null; this.gain = null; this.mode = 'none'; this.playing = false;
    }
  };

  // ====== Player State & Controls ======
  let player = null;
  let sourceFrames = 0, fps = 12;
  let playing = false;
  let playedMs = 0;
  let lastPlayTs = 0;
  let timelineOffset = 0;
  let loading = false;
  let lastName = '';
  let repairedParsed = null;
  const playerContainer = document.getElementById('player');

  function currentFrame() {
    if (AudioCtl.mode !== 'none') {
      const f = Math.floor(AudioCtl.currentTime() * fps);
      if (sourceFrames > 0) return Math.max(0, Math.min(f, sourceFrames - 1));
      return Math.max(0, f);
    }
    let f = timelineOffset;
    if (playing) f += Math.floor((playedMs + (performance.now() - lastPlayTs)) / 1000 * fps);
    else f += Math.floor(playedMs / 1000 * fps);
    if (sourceFrames > 0 && f >= sourceFrames) f = sourceFrames - 1;
    return Math.max(0, f);
  }

  function getCurrentTime() {
    if (AudioCtl.mode !== 'none') return AudioCtl.currentTime();
    return currentFrame() / (fps || 12);
  }

  function getTotalDuration() {
    return sourceFrames > 0 ? sourceFrames / (fps || 12) : 0;
  }

  async function playBuffer(u8, name, offsetFrame) {
    const ruffle = window.RufflePlayer.newest();
    if (!player) {
      player = ruffle.createPlayer();
      player.style.width = '100%';
      player.style.height = '100%';
      playerContainer.appendChild(player);
    }
    player.config = { autoplay: 'on', letterbox: 'on', scale: 'showAll' };
    timelineOffset = offsetFrame || 0;
    playedMs = 0;
    lastPlayTs = performance.now();
    playing = true;
    const copy = u8.slice();
    await player.load({ data: copy.buffer, swfFileName: name });
    try { player.volume = AudioCtl.mode !== 'none' ? 0 : currentVolumeGain; } catch (e) {}
    try { window.focus(); document.body.focus(); } catch (e) {}
  }

  async function loadSwf(buffer, name, startPosition) {
    loading = true;
    lastName = name;
    try {
      AudioCtl.destroy();
      const raw = await toUncompressedSwf(buffer);
      const parsed = parseSwf(raw);
      sourceFrames = parsed.frames;
      fps = parsed.fps || 12;
      const mp3 = extractMp3(parsed);
      let video = parsed;
      if (mp3 && mp3.length) {
        if (await AudioCtl.initFromMp3(mp3)) {
          video = dropSoundTags(parsed);
        } else {
          video = parseSwf(sanitizeMp3Stream(parsed));
        }
      }
      repairedParsed = video;

      const duration = getTotalDuration();
      postMsg({ type: 'ready', duration, fps, frames: sourceFrames });

      const startFrame = startPosition > 0 ? Math.round(startPosition * fps) : 0;
      if (startFrame > 0) {
        const seekData = buildSeekSwf(video, startFrame);
        await playBuffer(seekData, name, startFrame);
        if (AudioCtl.mode !== 'none') {
          try { await AudioCtl.play(startPosition); } catch (e) { playing = false; }
        }
      } else {
        await playBuffer(video.u8, name, 0);
        if (AudioCtl.mode !== 'none') {
          try { await AudioCtl.play(0); } catch (e) { playing = false; }
        }
      }
    } catch (e) {
      postMsg({ type: 'error', message: e && e.message ? e.message : String(e) });
    } finally {
      loading = false;
    }
  }

  async function seekTo(seconds) {
    if (!repairedParsed) return;
    const targetSec = Math.max(0, Math.min(seconds, getTotalDuration()));
    const frame = Math.max(0, Math.min(Math.round(targetSec * (fps || 12)), Math.max(0, sourceFrames - 1)));
    loading = true;
    try {
      AudioCtl.pause();
      const data = buildSeekSwf(repairedParsed, frame);
      await playBuffer(data, lastName, frame);
      if (AudioCtl.mode !== 'none') {
        try { await AudioCtl.play(frame / (fps || 12)); } catch (e) { playing = false; }
      }
      timelineOffset = frame;
      playedMs = 0;
      lastPlayTs = performance.now();
      postMsg({
        type: 'time',
        time: frame / (fps || 12),
        frame: frame,
        duration: getTotalDuration(),
        playing: playing
      });
    } catch (e) {
      postMsg({ type: 'error', message: 'Seek error: ' + (e && e.message ? e.message : String(e)) });
    } finally {
      loading = false;
    }
  }

  function setPlaying(p) {
    if (!player) return;
    playing = p;
    if (p) {
      lastPlayTs = performance.now();
      player.play();
      if (AudioCtl.mode !== 'none') AudioCtl.play().catch(() => {});
    } else {
      playedMs += performance.now() - lastPlayTs;
      player.pause();
      AudioCtl.pause();
    }
  }

  // ====== Public QFlash API ======
  window.QFlash = {
    async openUrl(url, name, startPosition) {
      try {
        const resp = await fetch(url);
        if (!resp.ok) throw new Error('加载媒体失败: HTTP ' + resp.status);
        const buf = await resp.arrayBuffer();
        await loadSwf(buf, name || 'courseware.swf', startPosition || 0);
      } catch (err) {
        postMsg({ type: 'error', message: err && err.message ? err.message : String(err) });
      }
    },
    play() {
      if (!playing) setPlaying(true);
    },
    pause() {
      if (playing) setPlaying(false);
    },
    togglePause() {
      setPlaying(!playing);
    },
    stop() {
      AudioCtl.pause();
      if (player) {
        try { player.pause(); } catch (e) {}
      }
      playing = false;
    },
    seek(seconds) {
      seekTo(seconds);
    },
    setVolume(vol) {
      const v = Math.max(0, Math.min(vol, 2.0));
      currentVolumeGain = v;
      if (AudioCtl.mode !== 'none') AudioCtl.setVolume(v);
      else if (player) player.volume = Math.min(1, v);
    }
  };

  // ====== Regular Progress Reporting ======
  setInterval(() => {
    if (!player || !sourceFrames) return;
    if (!loading) {
      let isP = false;
      try { isP = !!player.isPlaying; } catch (e) {}
      if (isP !== playing) setPlaying(isP);
      const dur = AudioCtl.duration();
      if (playing && AudioCtl.mode !== 'none' && dur > 0 && AudioCtl.currentTime() >= dur - 0.05) {
        setPlaying(false);
        postMsg({ type: 'ended' });
      }
      postMsg({
        type: 'time',
        time: getCurrentTime(),
        frame: currentFrame(),
        duration: getTotalDuration(),
        playing: playing
      });
    }
  }, 200);

  // ====== Mouse & Touch & Wheel & Keyboard Forwarding (Capture Phase) ======
  function onActivity() {
    postMsg({ type: 'userActivity' });
  }

  function onKeyDown(e) {
    onActivity();
    postMsg({
      type: 'keydown',
      key: e.key,
      code: e.code,
      keyCode: e.keyCode,
      altKey: e.altKey,
      ctrlKey: e.ctrlKey,
      shiftKey: e.shiftKey
    });

    const isMediaKey = ['Space', 'Escape', 'ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'KeyF', 'KeyM', 'KeyN', 'KeyP', 'F11'].includes(e.code) ||
                       e.keyCode === 32 || e.keyCode === 27 || (e.keyCode >= 37 && e.keyCode <= 40) || e.keyCode === 70 || e.keyCode === 77 || e.keyCode === 122;
    if (isMediaKey) {
      e.stopPropagation();
      e.stopImmediatePropagation();
      e.preventDefault();
    }
  }

  let lastClickTs = 0;
  let lastClickX = 0;
  let lastClickY = 0;
  let lastDblTs = 0;

  function handlePointerClick(e) {
    onActivity();
    const now = performance.now();
    const dx = Math.abs(e.clientX - lastClickX);
    const dy = Math.abs(e.clientY - lastClickY);
    if (now - lastClickTs < 350 && dx < 25 && dy < 25) {
      lastClickTs = 0;
      if (now - lastDblTs > 400) {
        lastDblTs = now;
        postMsg({ type: 'doubleClick' });
      }
    } else {
      lastClickTs = now;
      lastClickX = e.clientX;
      lastClickY = e.clientY;
      postMsg({ type: 'click', x: e.clientX, y: e.clientY });
    }
  }

  window.addEventListener('mousemove', onActivity, true);
  window.addEventListener('pointermove', onActivity, true);
  window.addEventListener('pointerdown', () => {
    if (AudioCtl.ctx && AudioCtl.ctx.state === 'suspended') AudioCtl.ctx.resume();
    onActivity();
  }, true);
  window.addEventListener('wheel', (e) => {
    onActivity();
    postMsg({ type: 'wheel', deltaY: e.deltaY });
  }, { capture: true, passive: true });
  window.addEventListener('click', handlePointerClick, true);
  window.addEventListener('keydown', onKeyDown, true);

  postMsg({ type: 'engineLoaded' });
})();
