/* Jarvis client: reactor orb, microphone (tap or hands-free "Jarvis"), spoken replies, result cards.
   Speech is recognised on the owner's server (offline Whisper). The vault is decrypted here, never on the server. */
"use strict";
const $ = s => document.querySelector(s);
const esc = s => String(s ?? "").replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
const store = { get(k, d) { try { const v = localStorage.getItem(k); return v === null ? d : JSON.parse(v); } catch { return d; } }, set(k, v) { try { localStorage.setItem(k, JSON.stringify(v)); } catch { } } };
async function api(path, opt = {}) {
  const r = await fetch(path, { credentials: "same-origin", ...opt });
  if (r.status === 401) { show(false); throw new Error("login"); }
  const j = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(j.detail || r.statusText);
  return j;
}
const post = (p, b) => api(p, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(b) });

/* ---------------- login ---------------- */
function show(app) { $("#login").classList.toggle("hide", app); $("#app").classList.toggle("hide", !app); }
$("#lb").onclick = async () => { $("#le").textContent = ""; try { await post("/api/login", { user: $("#lu").value, password: $("#lp").value }); show(true); boot(); } catch (e) { $("#le").textContent = e.message; } };
$("#lp").onkeydown = e => { if (e.key === "Enter") $("#lb").click(); };

/* ---------------- orb ---------------- */
const O = { mode: "idle", level: 0, t: 0 };   // idle | listening | thinking | speaking
/* The Windows app's floating orb mirrors the conversation (state + words) */
let orbTimer = 0;
function orbSync() {
  clearTimeout(orbTimer);
  orbTimer = setTimeout(() => {
    try { if (caps().includes("orb")) native("orb", { mode: O.mode, heard: ($("#heard") || {}).textContent || "", said: ($("#say") || {}).textContent || "" }).catch(() => { }); } catch { }
  }, 80);
}
function orbWatch() {
  const mo = new MutationObserver(orbSync);
  ["#heard", "#say"].forEach(s => { const el = document.querySelector(s); if (el) mo.observe(el, { childList: true, characterData: true, subtree: true }); });
}
if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", orbWatch); else orbWatch();
function setMode(m, label) {
  O.mode = m; O.drawnIdle = false; orbSync();
  $("#state").textContent = label ?? { idle: hands.on ? "Say “Jarvis …”" : "Tap the reactor to talk", listening: "Listening", thinking: "Thinking", speaking: "" }[m];
}
/* Light enough for phones: small canvas, no blur filters, ~24 fps idle / 40 fps active, paused when hidden or logged out */
(function orbLoop() {
  const c = $("#orb"), g = c.getContext("2d");
  const W = c.width = c.height = 360, R = W / 2;
  let last = 0;
  const frame = ts => {
    requestAnimationFrame(frame);
    if (document.hidden || $("#app").classList.contains("hide")) return;
    const active = O.mode !== "idle";
    if (!active && O.drawnIdle) return;                    // idle: one still frame, no work at all
    if (ts - last < 33) return;                            // ~30 fps while listening / thinking / speaking
    O.drawnIdle = !active && Math.abs((O.glow || 0) - 0.12) < 0.02;
    O.t += (ts - last) / 1000; last = ts;
    const target = O.mode === "listening" ? 0.25 + O.level * 1.6 : O.mode === "speaking" ? 0.35 + 0.25 * Math.abs(Math.sin(O.t * 9)) : O.mode === "thinking" ? 0.3 : 0.12 + 0.05 * Math.sin(O.t * 1.6);
    O.glow = (O.glow || 0) + (target - (O.glow || 0)) * 0.2;
    const hue = O.mode === "thinking" ? 200 + 20 * Math.sin(O.t * 4) : 195;
    g.clearRect(0, 0, W, W);
    const grd = g.createRadialGradient(R, R, R * 0.1, R, R, R);
    grd.addColorStop(0, `hsla(${hue},100%,70%,${0.55 * O.glow + 0.15})`); grd.addColorStop(0.45, `hsla(${hue},100%,55%,${0.18 * O.glow})`); grd.addColorStop(1, "transparent");
    g.fillStyle = grd; g.fillRect(0, 0, W, W);
    g.lineCap = "round";
    [[0.86, 2, 0.3, 1, 1], [0.74, 5, 0.55, -1.4, 10], [0.6, 3, 0.75, 2.2, 1], [0.46, 8, 0.9, -0.7, 3]].forEach(([r, w, a, sp, segs]) => {
      g.strokeStyle = `hsla(${hue},100%,${62 + 20 * O.glow}%,${a})`; g.lineWidth = w;
      for (let k = 0; k < segs; k++) {
        const s0 = O.t * sp * (O.mode === "thinking" ? 2.4 : 1) + k * (Math.PI * 2 / segs);
        g.beginPath(); g.arc(R, R, R * r, s0, s0 + Math.PI * 2 / segs - (segs > 1 ? 0.18 : 0)); g.stroke();
      }
    });
    g.strokeStyle = `hsla(${hue},100%,70%,0.35)`; g.lineWidth = 2; g.beginPath();
    for (let k = 0; k < 48; k++) {
      const ang = k / 48 * Math.PI * 2 + O.t * 0.2, len = 5 + (active ? 26 * O.glow * (0.6 + 0.4 * Math.sin(k * 1.7 + O.t * 8)) : 3), r0 = R * 0.9;
      g.moveTo(R + Math.cos(ang) * r0, R + Math.sin(ang) * r0); g.lineTo(R + Math.cos(ang) * (r0 + len * 0.6), R + Math.sin(ang) * (r0 + len * 0.6));
    }
    g.stroke();
    const cg = g.createRadialGradient(R, R, 0, R, R, R * 0.32);
    cg.addColorStop(0, "#fff"); cg.addColorStop(0.35, `hsla(${hue},100%,80%,1)`); cg.addColorStop(1, `hsla(${hue},100%,50%,0)`);
    g.fillStyle = cg; g.beginPath(); g.arc(R, R, R * (0.26 + 0.06 * O.glow), 0, Math.PI * 2); g.fill();
  };
  requestAnimationFrame(frame);
})();

/* ---------------- voice out ---------------- */
let voiceOn = store.get("jarvis.voice", true), voice = null;
function pickVoice() {
  if (!window.speechSynthesis) return null;
  const vs = speechSynthesis.getVoices();
  const want = [/Microsoft Ryan/i, /Google UK English Male/i, /Daniel/i, /Microsoft George/i, /Arthur/i, /en-GB/i, /Microsoft Guy/i, /en-US/i, /^en/i];
  for (const w of want) { const v = vs.find(v => w.test(v.name) || w.test(v.lang)); if (v) return v; }
  return vs[0] || null;
}
if ("speechSynthesis" in window) speechSynthesis.onvoiceschanged = () => voice = pickVoice();
const VOICE = { name: store.get("jarvis.voiceName", "george"), el: new Audio() };
/* Jarvis' voice is made on the server about 3x faster than real time: the reply is cut into short pieces, the first
   plays as soon as it is ready and the next ones are made while it plays. */
let speakGen = 0;
function chunks(text) {
  const out = [];
  for (let sn of text.match(/[^.!?;]+[.!?;]*\s*/g) || [text]) {
    sn = sn.trim(); if (!sn) continue;
    if (!out.length && sn.length > 70) {            // a short first piece makes Jarvis start talking sooner
      const i = sn.indexOf(", ", 18);
      if (i > 0 && i < 70) { out.push(sn.slice(0, i + 1)); sn = sn.slice(i + 2); }
    }
    if (out.length && out[out.length - 1].length + sn.length < 60) out[out.length - 1] += " " + sn; else out.push(sn);
  }
  return out;
}
async function speak(text) {
  if (!voiceOn || !text) return;
  const gen = ++speakGen, parts = chunks(text);
  const get = t => fetch("/api/speak", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ text: t, voice: VOICE.name, speed: 1.02 }) })
    .then(r => { if (!r.ok) throw new Error("voice"); return r.blob(); });
  let started = false;
  try {
    let next = get(parts[0]);
    for (let i = 0; i < parts.length; i++) {
      const blob = await next;
      if (gen !== speakGen) return;                              // interrupted
      next = i + 1 < parts.length ? get(parts[i + 1]) : null;    // make the next piece while this one plays
      if (!started) {
        started = true; duck(true); setMode("speaking"); if (hands.on && hands.stopper) hands.stopper();
        if (caps().includes("speaking")) native("speaking", { on: true }).catch(() => { });
      }
      const url = URL.createObjectURL(blob);
      await new Promise(res => { VOICE.el.src = url; VOICE.el.onended = VOICE.el.onerror = VOICE.el.onpause = res; VOICE.el.play().catch(res); });
      URL.revokeObjectURL(url);
      if (gen !== speakGen) return;
    }
  } catch { if (!started) await speakBrowser(text); }
  finally {
    if (started) { duck(false); if (caps().includes("speaking")) native("speaking", { on: false }).catch(() => { }); if (O.mode === "speaking") setMode("idle"); }
  }
}
function speakBrowser(text) {
  return new Promise(res => {
    if (!voiceOn || !text || !("speechSynthesis" in window)) return res();
    speechSynthesis.cancel();
    const u = new SpeechSynthesisUtterance(text);
    u.voice = voice || pickVoice(); u.rate = 1.04; u.pitch = 0.95;
    const talk = on => { if (caps().includes("speaking")) native("speaking", { on }).catch(() => { }); };   // the phone ignores "Hey Jarvis" from its own voice
    u.onend = u.onerror = () => { talk(false); if (O.mode === "speaking") setMode("idle"); res(); };
    talk(true); setMode("speaking"); speechSynthesis.speak(u);
  });
}
$("#voice").onclick = () => { voiceOn = !voiceOn; store.set("jarvis.voice", voiceOn); $("#voice").classList.toggle("on", voiceOn); if (!voiceOn) shush(); };
const shush = () => { speakGen++; try { window.speechSynthesis && speechSynthesis.cancel(); } catch { } VOICE.el.pause(); };   // Android web views have no speechSynthesis

/* ---------------- Jarvis' own music player (plays on the device you're talking on) ---------------- */
const PL = { el: new Audio(), list: [], i: 0, label: "" };
PL.el.preload = "auto";
const curSong = () => PL.list[PL.i];
function duck(on) { PL.el.volume = on ? 0.25 : 1; }
function plPlay(i) {
  PL.i = (i + PL.list.length) % PL.list.length; const s = curSong(); if (!s) return;
  PL.el.src = `/api/stream/${encodeURIComponent(s.id)}`; PL.el.play().catch(() => toastPlay());
  paintPlayer();
  if ("mediaSession" in navigator) {
    navigator.mediaSession.metadata = new MediaMetadata({ title: s.title, artist: s.artist, album: PL.label, artwork: s.albumId ? [{ src: `/api/cover/${s.albumId}`, sizes: "300x300" }] : [] });
    navigator.mediaSession.setActionHandler("nexttrack", () => plPlay(PL.i + 1));
    navigator.mediaSession.setActionHandler("previoustrack", () => plPlay(PL.i - 1));
  }
}
PL.el.onended = () => plPlay(PL.i + 1);
PL.el.onplay = PL.el.onpause = () => paintPlayer();
function toastPlay() { $("#mini").classList.remove("hide"); $("#mini .t").textContent = "Tap ▶ to start the music"; }
const NATIVE_MUSIC = { on: false };
function playerCmd(p) {
  if (!p) return;
  // in the phone app: play through Encore (phone media controls, lock screen, keeps going with the app closed)
  if (caps().includes("music.play") && (p.cmd === "play" || NATIVE_MUSIC.on)) {
    if (p.cmd === "play") {
      PL.el.pause();
      native("music.play", { songs: p.songs, i: 0 }).then(() => { NATIVE_MUSIC.on = true; }).catch(() => { NATIVE_MUSIC.on = false; PL.list = p.songs; PL.label = p.label || ""; plPlay(0); });
      return;
    }
    const key = { pause: "pause", resume: "play", toggle: "toggle", next: "next", prev: "prev" }[p.cmd];
    if (key) { native("media", { key }).catch(() => { }); return; }
  }
  if (p.cmd === "play") { PL.list = p.songs; PL.label = p.label || ""; plPlay(0); }
  else if (p.cmd === "pause") PL.el.pause();
  else if (p.cmd === "resume" || p.cmd === "toggle") PL.el.paused ? PL.el.play() : (p.cmd === "toggle" && PL.el.pause());
  else if (p.cmd === "next") plPlay(PL.i + 1);
  else if (p.cmd === "prev") plPlay(PL.i - 1);
}
function paintPlayer() {
  const s = curSong(), m = $("#mini"); if (!s) { m.classList.add("hide"); return; }
  m.classList.remove("hide");
  m.querySelector("img").src = s.albumId ? `/api/cover/${s.albumId}` : "/static/icon.svg";
  m.querySelector(".t").textContent = s.title; m.querySelector(".s").textContent = s.artist || "";
  m.querySelector("[data-p]").textContent = PL.el.paused ? "▶" : "❚❚";
}
$("#mini").addEventListener("click", e => { const b = e.target.closest("button"); if (!b) return; if (b.dataset.p !== undefined) PL.el.paused ? PL.el.play() : PL.el.pause(); if (b.dataset.n !== undefined) plPlay(PL.i + 1); if (b.dataset.b !== undefined) plPlay(PL.i - 1); });
const deviceKind = () => /iPad|Macintosh/.test(navigator.userAgent) && navigator.maxTouchPoints > 1 ? "ipad" : /Android|iPhone/.test(navigator.userAgent) ? "phone" : "laptop";
const clientCtx = () => { const s = curSong(); return { kind: (NB.info && NB.info.device) || deviceKind(), caps: caps(), app: NB.info ? NB.info.platform : null, playing: !!s && !PL.el.paused, song: s ? { id: s.id, title: s.title, artist: s.artist } : null }; };

/* ---------------- microphone ---------------- */
const mic = { stream: null, ctx: null, an: null, buf: null };
async function micOn() {
  if (mic.stream) return;
  mic.stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true } });
  mic.ctx = new (window.AudioContext || window.webkitAudioContext)();
  const src = mic.ctx.createMediaStreamSource(mic.stream);
  mic.an = mic.ctx.createAnalyser(); mic.an.fftSize = 1024; src.connect(mic.an);
  mic.buf = new Float32Array(mic.an.fftSize);
}
/* In the apps the background wake-word listener needs the microphone: never keep it open between turns. */
function micOff() {
  if (!mic.stream) return;
  try { mic.stream.getTracks().forEach(t => t.stop()); mic.ctx && mic.ctx.close(); } catch { }
  mic.stream = mic.ctx = mic.an = null;
}
function rms() { mic.an.getFloatTimeDomainData(mic.buf); let s = 0; for (const x of mic.buf) s += x * x; return Math.sqrt(s / mic.buf.length); }
const mime = () => ["audio/webm;codecs=opus", "audio/webm", "audio/mp4", "audio/ogg"].find(m => window.MediaRecorder && MediaRecorder.isTypeSupported(m)) || "";

/* Record one utterance: starts now (or when speech starts in hands-free), stops after ~1.1 s of silence. */
function record({ waitForSpeech = false, maxMs = 12000, giveUpMs = 0, onPartial } = {}) {
  return new Promise(async resolve => {
    const rec = new MediaRecorder(mic.stream, mime() ? { mimeType: mime() } : {});
    const chunks = []; let spoke = !waitForSpeech, lastVoice = performance.now(), began = performance.now(), done = false, noise = 0.006;
    rec.ondataavailable = e => { if (e.data.size) chunks.push(e.data); };
    rec.onstop = () => resolve(spoke ? new Blob(chunks, { type: rec.mimeType || "audio/webm" }) : null);
    rec.start(250);
    let lastPartial = 0;
    const tick = () => {
      if (done) return;
      const v = rms(); O.level = Math.min(1, v * 9);
      const now = performance.now();
      if (!spoke) noise = noise * 0.95 + v * 0.05;
      const loud = v > Math.max(0.018, noise * 2.6);
      if (loud) { lastVoice = now; if (!spoke) { spoke = true; began = now; } }
      if (spoke && onPartial && now - lastPartial > 1600 && now - began > 1200) { lastPartial = now; onPartial(new Blob(chunks, { type: rec.mimeType })); }
      const silentFor = now - lastVoice;
      if ((spoke && silentFor > 1100 && now - began > 600) || now - began > maxMs || (!spoke && waitForSpeech && (hands.stop || (giveUpMs && (now - began > giveUpMs || O.mode !== "listening"))))) { done = true; rec.stop(); O.level = 0; return; }
      requestAnimationFrame(tick);
    };
    tick();
  });
}

async function send(blob, mode = "main") {
  const fd = new FormData(); fd.append("audio", blob, "voice." + (blob.type.includes("wav") ? "wav" : blob.type.includes("mp4") ? "m4a" : blob.type.includes("ogg") ? "ogg" : "webm")); fd.append("mode", mode); fd.append("client", JSON.stringify(clientCtx()));
  return api("/api/listen", { method: "POST", body: fd });
}

/* Two ways to hear you:
   device - the device's own speech recognition (Google on Android/Chrome, Apple on iPad Safari, Microsoft in Edge):
            instant words while you speak, can listen continuously; the server only gets the text
   server - your own server's Whisper (private, slower); used where the device has none */
/* ---------------- native app bridge (Android app, Windows app, DevCon's Jarvis tab; see docs/NATIVE.md) ---------------- */
const NB = { pending: {}, info: null, onEvent: null };
const hasBridge = () => !!(window.JarvisNative || (window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.jarvis) || (window.chrome && window.chrome.webview));
function native(action, args = {}) {
  return new Promise((res, rej) => {
    if (!hasBridge()) return rej(new Error("no app"));
    const id = Math.random().toString(36).slice(2);
    NB.pending[id] = { res, rej };
    const msg = { id, action, args };
    if (window.JarvisNative) window.JarvisNative.post(JSON.stringify(msg));
    else if (window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.jarvis) window.webkit.messageHandlers.jarvis.postMessage(msg);
    else window.chrome.webview.postMessage(msg);
    setTimeout(() => { if (NB.pending[id]) { delete NB.pending[id]; rej(new Error("timeout")); } }, action === "listen.record" ? 30000 : action.startsWith("listen") ? 5000 : 30000);
  });
}
window.jarvisNative = m => {
  if (typeof m === "string") { try { m = JSON.parse(m); } catch { return; } }
  if (m.id && NB.pending[m.id]) { const p = NB.pending[m.id]; delete NB.pending[m.id]; m.ok ? p.res(m.data) : p.rej(new Error(m.error || "failed")); return; }
  if (m.event === "wake") {          // "Hey Jarvis" always starts listening, even if an earlier turn got stuck
    if (busy && O.mode === "listening") return;
    if (busy) { busy = false; if (NB.onEvent) { const f = NB.onEvent; NB.onEvent = null; f({ event: "speech_end" }); } }
    shush(); talk(); return;
  }
  if (NB.onEvent) NB.onEvent(m);
};
const caps = () => (NB.info && NB.info.caps) || [];
async function runNative(n) {
  try { return { rid: n.rid, ok: true, data: await native(n.action, n.args) }; }
  catch (e) { return { rid: n.rid, ok: false, error: e.message }; }
}

/* the app's own speech recognizer (on-device), same shape as srListen */
function appListen({ followUp = false, continuous = false, onText } = {}) {
  return new Promise(resolve => {
    let final = "", done = false, idle;
    const finish = () => { if (done) return; done = true; clearTimeout(idle); NB.onEvent = null; native("listen.stop").catch(() => { }); resolve(final.trim()); };
    const arm = ms => { clearTimeout(idle); idle = setTimeout(finish, ms); };
    NB.onEvent = m => {
      if (m.event === "speech") {
        O.level = Math.min(1, 0.3 + Math.random() * 0.5);
        if (m.final) { final += " " + m.text; if (onText && onText(final.trim(), true)) final = ""; if (!continuous) arm(1100); }
        else if (!continuous) arm(1600);
        if (!onText) { $("#heard").classList.add("partial"); $("#heard").textContent = (final + " " + (m.final ? "" : m.text)).trim(); }
      } else if (m.event === "speech_end" && !continuous) finish();
      else if (m.event === "speech_error") { $("#state").textContent = "Speech: " + m.error; if (!continuous) finish(); }
    };
    if (!continuous) arm(followUp ? 7000 : 9000);
    if (continuous) hands.stopper = finish;
    native("listen.start", { lang: store.get("jarvis.lang", "en-IN"), continuous }).catch(e => { $("#state").textContent = "Speech: " + e.message; finish(); });
  });
}

const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
let engine = store.get("jarvis.engine", hasBridge() ? "app" : SR ? "device" : "server");
if (engine === "device" && !SR) engine = hasBridge() ? "app" : "server";
if (engine === "app" && !hasBridge()) engine = SR ? "device" : "server";
let busy = false, follow = false;
const WAKE = /\b(?:hey |ok |okay )?(?:jarvis|jarvi|jervis|jarves|service|travis|harvest|jarwis)\b[,.!?]*\s*/i;

function srListen({ followUp = false, continuous = false, onText } = {}) {
  /* one recognition session; resolves with the final text (or "" if nothing was said) */
  return new Promise(resolve => {
    const r = new SR(); r.lang = store.get("jarvis.lang", "en-IN"); r.interimResults = true; r.continuous = continuous; r.maxAlternatives = 1;
    let final = "", heardAny = false, done = false, idle;
    const finish = () => { if (done) return; done = true; clearTimeout(idle); try { r.stop(); } catch { } resolve(final.trim()); };
    const arm = ms => { clearTimeout(idle); idle = setTimeout(finish, ms); };
    r.onresult = e => {
      let interim = ""; heardAny = true;
      for (let i = e.resultIndex; i < e.results.length; i++) {
        const t = e.results[i][0].transcript;
        if (e.results[i].isFinal) { final += " " + t; if (onText && onText(final.trim(), true)) { final = ""; } }
        else interim += t;
      }
      O.level = Math.min(1, 0.3 + Math.random() * 0.5);
      if (!onText) { $("#heard").classList.add("partial"); $("#heard").textContent = (final + " " + interim).trim(); }
      if (!continuous) arm(1300);    // stop ~1.3 s after you stop talking
    };
    r.onspeechend = () => { if (!continuous) arm(700); };
    r.onerror = e => { if (e.error === "not-allowed" || e.error === "service-not-allowed") { engine = "server"; store.set("jarvis.engine", "server"); } if (e.error !== "no-speech" && e.error !== "aborted") $("#state").textContent = "Speech: " + e.error; };
    r.onend = () => { O.level = 0; if (continuous && !done && hands.on) { try { r.start(); } catch { finish(); } } else finish(); };
    if (!continuous) arm(followUp ? 7000 : 9000);     // give you time to start talking
    srCurrent = r;
    try { r.start(); } catch { finish(); }
    if (continuous) hands.stopper = finish;
  });
}
let srCurrent = null;
/* "App" speech = the app's own recognizer (listen.start); the Windows app records instead (listen.record + Whisper). */
const appEngine = () => engine === "app" && caps().includes("listen.start");

let recordNext = false;   // the brain needs a recording of his voice next (voice ID setup): use the server recorder once
async function talk(followUp = false) {
  if (busy) return;
  const useDevice = (engine === "device" || appEngine()) && !recordNext;
  recordNext = false;
  busy = true; follow = false;
  const wasVol = PL.el.volume; PL.el.volume = Math.min(wasVol, 0.12);   // music quiet while you speak
  try {
    shush();
    setMode("listening", followUp ? "Listening… (tap to stop)" : "Listening…");
    if (!followUp) { $("#heard").textContent = ""; $("#say").textContent = ""; }
    if (useDevice) {
      const text = await (engine === "app" ? appListen : srListen)({ followUp });
      if (!text) { setMode("idle"); $("#heard").classList.remove("partial"); if (!followUp) $("#heard").textContent = "I didn't hear anything."; return; }
      $("#heard").classList.remove("partial"); $("#heard").textContent = text;
      await reply(post("/api/ask", { text, client: clientCtx() }));
    } else if (hasBridge() && caps().includes("listen.record")) {
      // in the app: the app records (the web mic only hears silence while "Hey Jarvis" listening holds the microphone)
      setMode("listening", "Listening… (recording your voice)");
      const d = await native("listen.record", { waitMs: followUp ? 8000 : 9000 }).catch(() => null);
      if (!d || !d.wav) { setMode("idle"); if (!followUp) $("#heard").textContent = "I didn't hear anything."; return; }
      const bin = atob(d.wav), u8 = new Uint8Array(bin.length);
      for (let i = 0; i < bin.length; i++) u8[i] = bin.charCodeAt(i);
      await reply(send(new Blob([u8], { type: "audio/wav" })));
    } else {
      await micOn();
      if (mic.ctx.state === "suspended") await mic.ctx.resume();
      $("#heard").classList.add("partial");
      let partialBusy = false;
      const blob = await record({ waitForSpeech: true, maxMs: 15000, giveUpMs: followUp ? 7000 : 9000,
        onPartial: async b => { if (partialBusy) return; partialBusy = true; try { const r = await send(b, "fast"); if (O.mode === "listening" && r.text) $("#heard").textContent = r.text; } catch { } partialBusy = false; }
      });
      if (hasBridge()) micOff();
      if (!blob) { setMode("idle"); $("#heard").classList.remove("partial"); if (!followUp) $("#heard").textContent = "I didn't hear anything."; return; }
      await reply(send(blob));
    }
  } catch (e) { if (e.message !== "login") setMode("idle", "Microphone: " + e.message); }
  finally {
    if (hasBridge()) micOff();             // never keep the web mic: the app's "Hey Jarvis" listener needs it
    busy = false; PL.el.volume = 1;
    if (follow) { follow = false; setTimeout(() => talk(true), 150); }     // keep the conversation going
  }
}
$("#orb").onclick = () => {
  if (O.mode === "speaking") { shush(); setMode("idle"); return; }
  if (O.mode === "listening" && (appEngine() || (hasBridge() && caps().includes("listen.record")))) { native("listen.stop").catch(() => { }); return; }
  if (O.mode === "listening" && srCurrent) { try { srCurrent.stop(); } catch { } return; }
  talk();
};

/* Hands-free: always listening, acts on anything said after "Jarvis". */
const hands = { on: false, stop: false, stopper: null };
async function handsLoop() {
  if (engine === "device" || appEngine()) {
    while (hands.on) {
      if (busy || O.mode === "speaking") { await new Promise(r => setTimeout(r, 300)); continue; }
      setMode("idle", "Say “Jarvis …”");
      let cmd = null;
      await (engine === "app" ? appListen : srListen)({ continuous: true, onText: t => {
        $("#heard").classList.add("partial"); $("#heard").textContent = t;
        const m = t.match(WAKE);
        if (!m) return true;                         // not for Jarvis: forget it
        cmd = t.slice(m.index + m[0].length).trim();
        hands.stopper && hands.stopper();
        return true;
      } });
      if (!hands.on || cmd === null) continue;
      $("#heard").classList.remove("partial");
      if (!cmd.trim()) { await speak(pick(["Yes, sir?", "At your service.", "Yes?"])); await talk(true); continue; }
      $("#heard").textContent = cmd;
      busy = true;
      try { await reply(post("/api/ask", { text: cmd, client: clientCtx() })); } finally { busy = false; }
      if (follow) { follow = false; await talk(true); }
    }
    setMode("idle"); return;
  }
  await micOn();
  while (hands.on) {
    if (busy || O.mode === "speaking") { await new Promise(r => setTimeout(r, 300)); continue; }
    setMode("idle");
    const blob = await record({ waitForSpeech: true, maxMs: 10000 });
    if (!hands.on || !blob) continue;
    try {
      const r = await send(blob, "fast");
      if (WAKE.test(r.text || "")) {
        busy = true; setMode("thinking"); $("#heard").textContent = r.text;
        const words = (r.text || "").replace(/^.*?\bjar\w*[,.!]?\s*/i, "").trim();
        if (!words) { await speak("Yes, sir?"); busy = false; await talk(true); continue; }
        await reply(send(blob));
        busy = false;
        if (follow) { follow = false; await talk(true); }
      }
    } catch { busy = false; }
  }
  setMode("idle");
}
const pick = a => a[Math.floor(Math.random() * a.length)];
$("#hands").onclick = async () => {
  hands.on = !hands.on; hands.stop = !hands.on; $("#hands").classList.toggle("on", hands.on); store.set("jarvis.hands", hands.on);
  if (caps().includes("wake.set")) {
    // Android: the app's own low-power wake-word detector listens (also in the background) and sends {event:"wake"};
    // no recognizer loop in the page, which made the phone lag
    native("wake.set", { on: hands.on }).catch(e => { hands.on = false; $("#hands").classList.remove("on"); setMode("idle", "Hey Jarvis: " + e.message); });
    setMode("idle"); return;
  }
  if (!hands.on) { hands.stopper && hands.stopper(); try { srCurrent && srCurrent.abort(); } catch { } setMode("idle"); return; }
  try { await handsLoop(); } catch (e) { hands.on = false; $("#hands").classList.remove("on"); setMode("idle", "Microphone: " + e.message); }
};

/* ---------------- replies & cards ---------------- */
async function ask(text) {
  shush();
  $("#heard").classList.remove("partial"); $("#heard").textContent = text; $("#say").textContent = "";
  await reply(post("/api/ask", { text, client: clientCtx() }));
}
async function reply(promise) {
  setMode("thinking");
  let r, filler = null;
  const ft = 0;   // no "One moment, sir." filler any more: the owner wants the answer itself, nothing before it
  try { r = await promise; } catch (e) { clearTimeout(ft); setMode("idle"); if (e.message !== "login") $("#say").textContent = e.message; return; }
  clearTimeout(ft);
  if (filler) await filler;
  $("#heard").classList.remove("partial");
  if (r.heard !== undefined) $("#heard").textContent = r.heard || "I didn't catch that.";
  $("#say").textContent = r.say || "";
  (r.cards || (r.card ? [r.card] : [])).forEach(addCard);
  if (r.ai_offer) addCard({ type: "ask", text: "Use AI for this?", buttons: [["Granted", "granted"], ["For 10 minutes", "granted for 10 minutes"], ["No", "no"]] });
  if (r.confirm) addCard({ type: "ask", text: r.say, buttons: [["Yes, do it", "yes"], ["Cancel", "no"]] });
  if (r.player) playerCmd(r.player);
  if (r.native) {                       // a device action for this device (calendar, alarm, call...): run it, then let the brain answer
    if (r.say) await speak(r.say);
    const res = await runNative(r.native);
    return reply(post("/api/native/done", res));
  }
  if (r.via && r.via !== "offline") $("#state").textContent = "answered by " + r.via;
  if (r.say) await speak(r.say); else setMode("idle");
  // conversation: keep listening a few seconds for an answer or a follow-up (not while music just started)
  const musicStarted = r.player && r.player.cmd === "play";
  if (r.record) {                       // voice ID setup: record his next sentence (even with on-device speech or conversation mode off)
    recordNext = true;
    if (busy) follow = true; else setTimeout(() => talk(true), 150);
    return;
  }
  if (convoOn && (r.ai_offer || r.confirm || (!musicStarted && r.skill !== "cancel"))) {
    // the running listener picks it up when it finishes (the app's wake detector is not a page listener)
    if (busy || (hands.on && !caps().includes("wake.set"))) follow = true;
    else setTimeout(() => talk(true), 150);
  }
}
function addCard(c) {
  const el = document.createElement("div"); el.className = "card";
  const rows = items => items.map(i => `<div class="row"><div class="n"><div class="t">${esc(i.title)}</div>${i.sub ? `<div class="s">${esc(i.sub)}</div>` : ""}</div>${i.play ? `<button class="pbtn" data-q="${esc(i.play.kind === "song" ? "play " + i.title : "play " + (i.play.kind === "video" ? "the video " : "") + (i.play.q || i.title))}">▶</button>` : ""}</div>`).join("");
  if (c.type === "list") el.innerHTML = `<h2>${esc(c.title)}</h2>${rows(c.items || []) || '<div class="s">Nothing here.</div>'}`;
  else if (c.type === "stats") el.innerHTML = `<h2>${esc(c.title)}</h2><div class="tiles">${c.tiles.map(t => `<div class="tile"><b>${esc(t.value)}</b><span>${esc(t.label)}</span></div>`).join("")}</div>`;
  else if (c.type === "status") el.innerHTML = `<h2>${esc(c.title)}</h2>${c.rows.map(r => `<div class="row"><span class="dot ${r.ok ? "ok" : "bad"}"></span><div class="n"><div class="t">${esc(r.name)}</div>${r.sub ? `<div class="s">${esc(r.sub)}</div>` : ""}</div></div>`).join("")}`;
  else if (c.type === "help") el.innerHTML = `<h2>What I can do offline</h2>${Object.entries(c.groups).map(([g, xs]) => `<div class="grp"><b>${esc(g)}</b>${xs.map(x => `<div>${esc(x.help)}${x.example ? ` — <i>“${esc(x.example)}”</i>` : ""}</div>`).join("")}</div>`).join("")}`;
  else if (c.type === "ask") { el.innerHTML = `<div>${esc(c.text)}</div><div class="ask">${c.buttons.map(([l, v], i) => `<button class="${i ? "" : "p"}" data-q="${esc(v)}">${esc(l)}</button>`).join("")}</div>`; }
  else if (c.type === "timer") return timerCard(el, c);
  else if (c.type === "vault") return vaultCard(el, c);
  el.addEventListener("click", e => { const b = e.target.closest("[data-q]"); if (b) { if (c.type === "ask") el.remove(); ask(b.dataset.q); } });
  $("#cards").prepend(el);
  while ($("#cards").children.length > 8) $("#cards").lastChild.remove();
}

/* timers keep running while the page is open; they are saved so a refresh doesn't lose them */
const timers = store.get("jarvis.timers", []);
function timerCard(el, c, endAt) {
  const t = { id: Date.now() + Math.random(), label: c.label, end: endAt || Date.now() + c.seconds * 1000 };
  if (!endAt) { timers.push(t); store.set("jarvis.timers", timers); }
  el.innerHTML = `<h2>${esc(c.label)}</h2><div class="timer">--:--</div><div class="ask"><button data-x>Cancel</button></div>`;
  const out = el.querySelector(".timer");
  const tick = () => {
    if (!el.isConnected) return;
    const left = Math.max(0, t.end - Date.now()), s = Math.ceil(left / 1000);
    out.textContent = `${s >= 3600 ? Math.floor(s / 3600) + ":" : ""}${String(Math.floor(s % 3600 / 60)).padStart(2, "0")}:${String(s % 60).padStart(2, "0")}`;
    if (left <= 0) { finish(); return; }
    setTimeout(tick, 250);
  };
  const remove = () => { const i = timers.findIndex(x => x.end === t.end); if (i >= 0) timers.splice(i, 1); store.set("jarvis.timers", timers); };
  const finish = () => {
    remove(); out.textContent = "Done"; beep();
    try { if (Notification.permission === "granted") new Notification("Jarvis", { body: `${c.label} is done` }); } catch { }
    speak(`Your ${c.label} is done.`);
  };
  el.querySelector("[data-x]").onclick = () => { remove(); el.remove(); };
  try { if (window.Notification && Notification.permission === "default") Notification.requestPermission(); } catch { }
  $("#cards").prepend(el); tick();
}
function beep() { try { const a = new (window.AudioContext || window.webkitAudioContext)(); [0, .35, .7].forEach(d => { const o = a.createOscillator(), g = a.createGain(); o.frequency.value = 880; g.gain.value = .15; o.connect(g); g.connect(a.destination); o.start(a.currentTime + d); o.stop(a.currentTime + d + .2); }); } catch { } }

/* vault: the master password stays in this tab's memory only; entries are decrypted here (Clipvault's format) */
const V = { key: null };
const b64d = s => Uint8Array.from(atob(s), c => c.charCodeAt(0));
async function vaultKey(pw, meta) {
  const base = await crypto.subtle.importKey("raw", new TextEncoder().encode(pw), "PBKDF2", false, ["deriveBits"]);
  const raw = await crypto.subtle.deriveBits({ name: "PBKDF2", salt: b64d(meta.salt), iterations: meta.iterations, hash: "SHA-256" }, base, 256);
  const key = await crypto.subtle.importKey("raw", raw, { name: "AES-GCM" }, false, ["decrypt"]);
  const ok = await vopen(key, meta.check_iv, meta.check_ct).then(t => t === "clipvault-check-v1", () => false);
  return ok ? key : null;
}
const vopen = async (key, iv, ct) => new TextDecoder().decode(await crypto.subtle.decrypt({ name: "AES-GCM", iv: b64d(iv) }, key, b64d(ct)));
async function vaultCard(el, c) {
  $("#cards").prepend(el);
  const d = await api("/api/vault");
  if (!d.meta) { el.innerHTML = "<h2>Vault</h2><div>You don't have a Clipvault vault yet.</div>"; speak("You don't have a vault yet."); return; }
  const search = async () => {
    const found = [];
    for (const e of d.entries) {
      try { const o = JSON.parse(await vopen(V.key, e.iv, e.ct)); found.push(o); } catch { }
    }
    const q = c.q.toLowerCase().replace(/\b(key|password|api key|token|login|account|code)\b/g, m => m).trim();
    const words = q.split(/\s+/).filter(w => w.length > 1 && !["my", "the", "a", "an"].includes(w));
    const hay = o => [o.title, o.name, o.username, o.url, o.notes, ...(o.tags || [])].filter(Boolean).join(" ").toLowerCase();
    const scored = found.map(o => ({ o, s: words.filter(w => hay(o).includes(w)).length })).filter(x => x.s).sort((a, b) => b.s - a.s);
    const best = scored.filter(x => x.s === (scored[0] || {}).s).map(x => x.o);
    if (!best.length) { el.innerHTML = `<h2>Vault</h2><div>Nothing like “${esc(c.q)}” is stored in your vault.</div>`; speak(`No, nothing like ${c.q} is in your vault.`); return; }
    el.innerHTML = `<h2>Vault · ${best.length} match${best.length > 1 ? "es" : ""}</h2>` + best.slice(0, 6).map(o => `<div class="row"><div class="n"><div class="t">${esc(o.title || o.name || "Untitled")}</div><div class="s">${esc(o.username || o.url || o.category || "")}</div>${o.password || o.secret || o.value ? `<div class="s secret" title="Tap to show">${esc(o.password || o.secret || o.value)}</div>` : ""}</div></div>`).join("") + `<div class="s" style="margin-top:8px">Tap a blurred value to show it. Nothing is spoken aloud.</div>`;
    el.querySelectorAll(".secret").forEach(s => s.onclick = () => s.classList.toggle("show"));
    speak(`Yes. ${best[0].title || best[0].name || "It"} is in your vault.`);
  };
  if (V.key) return search();
  el.innerHTML = `<h2>Vault</h2><div class="vault">Enter your Clipvault master password to check “${esc(c.q)}”. It stays on this device.<input type="password" placeholder="Master password" autocomplete="off"><div class="ask"><button class="p">Check</button></div><div class="err"></div></div>`;
  speak("Enter your vault password on screen.");
  const inp = el.querySelector("input"), go = async () => { el.querySelector(".err").textContent = "Checking…"; V.key = await vaultKey(inp.value, d.meta); inp.value = ""; if (!V.key) { el.querySelector(".err").textContent = "Wrong master password"; return; } search(); setTimeout(() => V.key = null, 10 * 60 * 1000); };
  el.querySelector("button").onclick = go; inp.onkeydown = e => { if (e.key === "Enter") go(); }; inp.focus();
}

/* ---------------- settings: AI providers, voice, conversation ---------------- */
let convoOn = store.get("jarvis.convo", true);
let settingsEl = null;
function closeSettings() { document.querySelectorAll(".settings-card").forEach(x => x.remove()); settingsEl = null; }
document.addEventListener("click", e => { if (settingsEl && !e.target.closest(".settings-card") && !e.target.closest("#gear")) closeSettings(); }, true);
async function openSettings() {
  if (settingsEl) { closeSettings(); return; }
  closeSettings();
  const d = await api("/api/providers"), ai = await api("/api/ai-settings");
  const el = document.createElement("div"); el.className = "card settings-card"; settingsEl = el;
  const voices = [["george", "George (British)"], ["lewis", "Lewis (British)"], ["daniel", "Daniel (British)"], ["fable", "Fable (British)"], ["michael", "Michael (American)"], ["emma", "Emma (British)"]];
  el.innerHTML = `<h2>Settings</h2>
    <div class="row"><div class="n"><div class="t">Voice</div></div><select id="sv">${voices.map(([k, l]) => `<option value="${k}" ${k === VOICE.name ? "selected" : ""}>${l}</option>`).join("")}</select></div>
    <div class="row"><div class="n"><div class="t">Speech recognition</div><div class="s">Device = this device's own (instant, continuous; Chrome/Edge send audio to Google/Microsoft). Server = your Whisper (private, slower).</div></div>
      <select id="se2">${hasBridge() ? `<option value="app" ${engine === "app" ? "selected" : ""}>App (on-device)</option>` : ""}${SR ? `<option value="device" ${engine === "device" ? "selected" : ""}>Device</option>` : ""}<option value="server" ${engine === "server" ? "selected" : ""}>Server</option></select></div>
    <div class="row"><div class="n"><div class="t">Accent</div></div><select id="sl">${[["en-IN", "English (India)"], ["en-GB", "English (UK)"], ["en-US", "English (US)"]].map(([k, l]) => `<option value="${k}" ${store.get("jarvis.lang", "en-IN") === k ? "selected" : ""}>${l}</option>`).join("")}</select></div>
    <div class="row"><div class="n"><div class="t">Keep listening after I answer</div><div class="s">For replies and follow-ups, like a conversation</div></div><input type="checkbox" id="sc" ${convoOn ? "checked" : ""}></div>
    <div class="row"><div class="n"><div class="t">Use my Claude subscription too</div><div class="s">Off: only the free models (and the offline one) answer</div></div><input type="checkbox" id="suc" ${ai.use_claude ? "checked" : ""}></div>
    <div class="row"><div class="n"><div class="t">AI understands everything</div><div class="s">On: the AI reads the conversation and runs the commands. Off: fixed phrases first (works offline)</div></div><input type="checkbox" id="saif" ${ai.ai_first !== false ? "checked" : ""}></div>
    <div class="row"><div class="n"><div class="t">Ask before using online AI</div><div class="s">Off: Jarvis just uses it (faster, smarter answers)</div></div><input type="checkbox" id="saf" ${ai.ask_first ? "checked" : ""}></div>
    <div class="row"><div class="n"><div class="t">Free AI keys (Groq, Cerebras, Gemini, OpenRouter…)</div><div class="s">Add them in the FreeLLMAPI dashboard</div></div></div>
    <h2 style="margin-top:16px">AI models</h2><div class="s" style="margin-bottom:6px">Jarvis keeps the conversation itself, so switching model keeps the context. Online ones answer in this order (first that works), then the offline one.</div>
    <div id="pl">${d.providers.map((p, i) => `<div class="row"><span class="dot ${p.enabled && (p.kind !== "openai" || p.key_hint) ? "ok" : "bad"}"></span><div class="n"><div class="t">${esc(p.name)} ${p.cloud ? "" : "· offline"}${d.prefer === p.id ? " · preferred" : ""}</div><div class="s">${esc(p.model || "no model chosen")} ${p.key_hint ? "· key " + esc(p.key_hint) : p.kind === "openai" ? "· no key" : ""}</div></div>
      <button class="pbtn" data-edit="${p.id}" title="Edit">✎</button><button class="pbtn" data-test="${p.id}" title="Test">✓</button>${i > 0 ? `<button class="pbtn" data-up="${p.id}" data-i="${i}" title="Move up">↑</button>` : ""}</div>`).join("")}</div>
    <div class="ask"><select id="np">${d.presets.map(x => `<option>${esc(x)}</option>`).join("")}</select><button class="p" id="add">Add provider</button><button id="close">Close</button></div><div class="err" id="se"></div>`;
  $("#cards").prepend(el);
  if (caps().includes("calltranslate.status")) callTranslateSettings(el);
  if (caps().includes("ambient.status")) ambientSettings(el);
  if (caps().includes("meetingtranslate.status")) meetingTranslateSettings(el);
  el.querySelector("#sv").onchange = e => { VOICE.name = e.target.value; store.set("jarvis.voiceName", VOICE.name); speak("Hello, this is my new voice."); };
  el.querySelector("#suc").onchange = e => post("/api/ai-settings", { use_claude: e.target.checked });
  el.querySelector("#saif").onchange = e => post("/api/ai-settings", { ai_first: e.target.checked });
  el.querySelector("#saf").onchange = e => post("/api/ai-settings", { ask_first: e.target.checked });
  el.querySelector("#se2").onchange = e => { engine = e.target.value; store.set("jarvis.engine", engine); };
  el.querySelector("#sl").onchange = e => store.set("jarvis.lang", e.target.value);
  el.querySelector("#sc").onchange = e => { convoOn = e.target.checked; store.set("jarvis.convo", convoOn); };
  el.querySelector("#close").onclick = closeSettings;
  el.querySelector("#add").onclick = () => editProvider({ preset: el.querySelector("#np").value, name: el.querySelector("#np").value, kind: "openai", cloud: true }, el);
  el.addEventListener("click", async e => {
    const b = e.target.closest("button"); if (!b) return;
    if (b.dataset.test) { el.querySelector("#se").textContent = "Testing…"; const r = await post(`/api/providers/${b.dataset.test}/test`, {}); el.querySelector("#se").textContent = r.ok ? `OK in ${r.ms} ms: ${r.reply}` : r.error; }
    if (b.dataset.up) { await post("/api/providers", { id: b.dataset.up, order: +b.dataset.i - 1 }); closeSettings(); openSettings(); }
    if (b.dataset.edit) editProvider(d.providers.find(p => p.id === b.dataset.edit), el);
  });
}
/* Phone only: listening memory (transcribes speech around the phone, on the phone; text kept 7 days on the server) */
async function ambientSettings(el) {
  const box = document.createElement("div");
  el.querySelector("h2").after(box);
  let s = {};
  try { s = await native("ambient.status"); } catch { }
  box.innerHTML = `<h2 style="margin-top:4px">Listening memory</h2>
    <div class="row"><div class="n"><div class="t">Remember what's said around me</div><div class="s">The phone turns speech near it into text (on the phone, only while someone talks). Text only, kept 7 days on your server, then just a daily summary. Jarvis only uses it when you ask. Paused during calls.${s.lastText ? " Last heard: “" + esc(s.lastText) + "”" : ""}</div></div><input type="checkbox" id="amb" ${s.on ? "checked" : ""}></div>
    ${"media" in s ? `<div class="row"><div class="n"><div class="t">Also hear the phone's own sound</div><div class="s">Videos, music and anything else playing on the phone (also on headphones) is transcribed too, together with the room. Needs the call-translate helper; apps that block recording (e.g. Netflix) stay silent. Now: ${esc(s.deviceAudio || "off")}</div></div><input type="checkbox" id="ambm" ${s.media ? "checked" : ""}></div>` : ""}
    <div class="row"><div class="n"><div class="t">My language</div><div class="s">German from TV / people around you is picked up too when the phone supports switching</div></div><select id="ambl">${[["en-IN", "English (India)"], ["en-GB", "English (UK)"], ["en-US", "English (US)"], ["de-DE", "German"]].map(([k, l]) => `<option value="${k}" ${s.lang === k ? "selected" : ""}>${l}</option>`).join("")}</select></div>`;
  box.querySelector("#amb").onchange = e => native("ambient.set", { on: e.target.checked }).catch(() => { });
  box.querySelector("#ambm")?.addEventListener("change", e => native("ambient.set", { media: e.target.checked }).catch(() => { }));
  box.querySelector("#ambl").onchange = e => native("ambient.set", { lang: e.target.value }).catch(() => { });
}
/* Phone only: live call translation (Jarvis' own helper via wireless debugging) */
async function callTranslateSettings(el) {
  const box = document.createElement("div");
  el.querySelector("h2").after(box);
  const render = async () => {
    let s = {};
    try { s = await native("calltranslate.status"); } catch (e) { s = { error: e.message }; }
    const state = s.helper === "running" ? "Ready" : s.paired ? "Paired · helper stopped (tap Connect)" : "Not set up";
    box.innerHTML = `<h2 style="margin-top:4px">Call translate</h2>
      <div class="row"><span class="dot ${s.helper === "running" ? "ok" : "bad"}"></span><div class="n"><div class="t">${esc(state)}</div><div class="s">Shows what the other person says in a call, ${esc(s.lang === "auto" ? "DE/EN/HI" : (s.from || "de").slice(0, 2).toUpperCase())} → ${esc((s.to || "en").toUpperCase())}, next to the Jarvis bubble</div></div>
        <button class="pbtn" id="ctc" title="Connect wireless debugging" style="width:auto;padding:0 12px">Connect</button></div>
      <div class="s" style="margin:-2px 0 8px">Connect = one-time pairing: turn on Developer options → Wireless debugging → “Pair device with pairing code”, then type the code into the Jarvis notification. After that Jarvis switches wireless debugging on and off by itself.</div>
      <div class="row"><div class="n"><div class="t">Suggest replies</div><div class="s">While translating: 2 short replies you can say, in their language with the meaning</div></div><input type="checkbox" id="cts" ${s.suggest !== false ? "checked" : ""}></div>
      <div class="row"><div class="n"><div class="t">When a call starts</div></div><select id="ctm">${[["ask", "Ask me"], ["auto", "Always translate"], ["off", "Off"]].map(([k, l]) => `<option value="${k}" ${(s.enabled === false ? "off" : s.mode) === k ? "selected" : ""}>${l}</option>`).join("")}</select></div>
      <div class="row"><div class="n"><div class="t">Online meetings too</div><div class="s">Teams, Zoom, Meet, WhatsApp and other app calls, and meetings in the browser: same captions and replies${s.meeting && s.meeting.active ? ` · now: ${esc(s.meeting.app || "meeting")}` : ""}</div></div><input type="checkbox" id="ctmeet" ${s.meet !== false ? "checked" : ""}></div>
      <div class="row"><div class="n"><div class="t">They speak</div></div><select id="ctf">${[["de-DE", "German"], ["en-IN", "English"], ["hi-IN", "Hindi"], ["auto", "Any of the three"]].map(([k, l]) => `<option value="${k}" ${(s.lang || s.from) === k ? "selected" : ""}>${l}</option>`).join("")}</select></div>
      <div class="row"><div class="n"><div class="t">Show in</div></div><select id="ctt">${[["en", "English"], ["de", "German"], ["hi", "Hindi"]].map(([k, l]) => `<option value="${k}" ${(s.to || "en") === k ? "selected" : ""}>${l}</option>`).join("")}</select></div>`;
    box.querySelector("#ctc").onclick = async () => { box.querySelector("#ctc").textContent = "…"; try { await native("calltranslate.setup"); } catch { } setTimeout(render, 2500); };
    box.querySelector("#cts").onchange = e => native("calltranslate.set", { suggest: e.target.checked }).catch(() => { });
    box.querySelector("#ctmeet").onchange = e => native("calltranslate.set", { meet: e.target.checked }).catch(() => { });
    box.querySelector("#ctf").onchange = e => native("calltranslate.set", { from: e.target.value }).catch(() => { });
    box.querySelector("#ctt").onchange = e => native("calltranslate.set", { to: e.target.value }).catch(() => { });
    box.querySelector("#ctm").onchange = e => native("calltranslate.set", e.target.value === "off" ? { on: false } : { on: true, mode: e.target.value }).catch(() => { });
  };
  render();
}
/* Laptop only: live captions of what the others say in Teams / Zoom / Meet…, hidden from screen sharing */
async function meetingTranslateSettings(el) {
  const box = document.createElement("div");
  el.querySelector("h2").after(box);
  let s = {};
  try { s = await native("meetingtranslate.status"); } catch { }
  const langs = [["de", "German"], ["en", "English"], ["fr", "French"], ["es", "Spanish"], ["it", "Italian"], ["nl", "Dutch"], ["pl", "Polish"], ["tr", "Turkish"], ["hi", "Hindi"], ["auto", "Any (detect)"]];
  const opt = (v, list) => list.map(([k, l]) => `<option value="${k}" ${(v || "").slice(0, k === "auto" ? 4 : 2) === k ? "selected" : ""}>${l}</option>`).join("");
  box.innerHTML = `<h2 style="margin-top:4px">Meeting translate</h2>
    <div class="row"><span class="dot ${s.running ? "ok" : "bad"}"></span><div class="n"><div class="t">${s.running ? "Translating " + esc(s.app || "") : "Not translating"}</div><div class="s">Captions of what the others say in Teams, Zoom, Meet and other call apps. Invisible in screen sharing. Ctrl+Alt+T show/hide, Ctrl+Alt+M move.</div></div></div>
    <div class="row"><div class="n"><div class="t">When a meeting starts</div></div><select id="mtm">${[["ask", "Ask me"], ["auto", "Always translate"], ["off", "Off"]].map(([k, l]) => `<option value="${k}" ${s.mode === k ? "selected" : ""}>${l}</option>`).join("")}</select></div>
    <div class="row"><div class="n"><div class="t">They speak</div></div><select id="mtf">${opt(s.from, langs)}</select></div>
    <div class="row"><div class="n"><div class="t">Translate to</div></div><select id="mtt">${opt(s.to, langs.slice(0, -1))}</select></div>`;
  box.querySelector("#mtm").onchange = e => native("meetingtranslate.set", { mode: e.target.value }).catch(() => { });
  box.querySelector("#mtf").onchange = e => native("meetingtranslate.set", { from: e.target.value }).catch(() => { });
  box.querySelector("#mtt").onchange = e => native("meetingtranslate.set", { to: e.target.value }).catch(() => { });
}
async function editProvider(p, parent) {
  document.querySelectorAll(".provider-card").forEach(x => x.remove());
  const el = document.createElement("div"); el.className = "card vault settings-card provider-card";
  el.innerHTML = `<h2>${esc(p.name || "Provider")}</h2>
    <input id="pn" placeholder="Name" value="${esc(p.name || "")}">
    ${p.kind === "openai" ? `<input id="pb" placeholder="Base URL (OpenAI-compatible)" value="${esc(p.base || "")}"><input id="pk" type="password" placeholder="${p.key_hint ? "API key saved (" + esc(p.key_hint) + ") — paste to replace" : "API key"}">` : ""}
    <div class="row"><input id="pm" placeholder="Model" value="${esc(p.model || "")}" list="pml"><datalist id="pml"></datalist><button class="pbtn" id="lm" title="List models">⟳</button></div>
    <div class="row"><div class="n"><div class="t">Enabled</div></div><input type="checkbox" id="pe" ${p.enabled !== false ? "checked" : ""}></div>
    <div class="ask"><button class="p" id="ps">Save</button><button id="pp">Prefer this one</button>${p.id && p.kind === "openai" ? `<button id="pd">Delete</button>` : ""}<button id="pc">Close</button></div><div class="err" id="pe2"></div>`;
  parent.after(el);
  const val = () => ({ id: p.id, preset: p.preset, name: el.querySelector("#pn").value, model: el.querySelector("#pm").value, enabled: el.querySelector("#pe").checked,
    ...(p.kind === "openai" ? { base: el.querySelector("#pb").value, key: el.querySelector("#pk").value } : {}) });
  const reopen = () => { closeSettings(); openSettings(); };
  el.querySelector("#ps").onclick = async () => { const r = await post("/api/providers", val()); p.id = r.id; reopen(); };
  el.querySelector("#pp").onclick = async () => { const r = await post("/api/providers", val()); await post("/api/prefer", { id: r.id }); reopen(); };
  el.querySelector("#pc").onclick = () => el.remove();
  if (el.querySelector("#pd")) el.querySelector("#pd").onclick = async () => { await api(`/api/providers/${p.id}`, { method: "DELETE" }); reopen(); };
  el.querySelector("#lm").onclick = async () => {
    try { if (!p.id) { const r = await post("/api/providers", val()); p.id = r.id; } const r = await api(`/api/providers/${p.id}/models`); el.querySelector("#pml").innerHTML = r.models.map(m => `<option value="${esc(m)}">`).join(""); el.querySelector("#pe2").textContent = `${r.models.length} models — pick one in the Model box (free ones often end in :free)`; }
    catch (e) { el.querySelector("#pe2").textContent = e.message; }
  };
}
$("#gear").onclick = openSettings;

/* ---------------- text box ---------------- */
$("#f").onsubmit = e => { e.preventDefault(); const t = $("#q").value.trim(); if (!t) return; $("#q").value = ""; ask(t); };

/* ---------------- start ---------------- */
async function boot() {
  if (hasBridge()) { try { NB.info = await native("info"); } catch { } }
  if (new URLSearchParams(location.search).get("listen") === "1") setTimeout(() => talk(), 600);
  $("#voice").classList.toggle("on", voiceOn);
  timers.slice().forEach(t => { const el = document.createElement("div"); el.className = "card"; if (t.end > Date.now()) timerCard(el, { label: t.label }, t.end); });
  const e = await api("/api/ears").catch(() => ({}));
  if (!e.ready) setMode("idle", "Speech engine is starting… you can type meanwhile");
  if (store.get("jarvis.hands", false) && !caps().includes("wake.set")) $("#hands").click();
  if (caps().includes("wake.get")) { try { const w = await native("wake.get"); hands.on = !!w.on; $("#hands").classList.toggle("on", hands.on); } catch { } }
  if ("serviceWorker" in navigator) navigator.serviceWorker.register("/static/sw.js").catch(() => { });
}
api("/api/me").then(() => { show(true); boot(); }).catch(() => { });
