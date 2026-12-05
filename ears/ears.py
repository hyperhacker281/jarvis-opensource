"""Speech to text, fully offline once the models are downloaded (first start, into volume /models).
POST /transcribe (multipart: audio=<any format ffmpeg reads>, prompt=<names to expect>, mode=fast|main|careful,
language=en|de|...|auto) -> {text, seconds}. Not English: fast/main use the multilingual models (multifast/multi)."""
import os, subprocess, tempfile, threading, time
import numpy as np
from fastapi import FastAPI, File, Form, UploadFile
from fastapi.responses import Response
from faster_whisper import WhisperModel

# fast = live words while you speak, main = the normal pass (~3 s), careful = re-listen when main wasn't understood (~11 s)
# multi / multifast = other languages (meeting translate on the laptop). Measured 2026-11-21 on this VM (4 cores, int8),
# German 6-8 s clips: base 1.2-1.5 s, small 3.5 s (better), large-v3-turbo 11-13 s (slower than real time, too slow live)
NAMES = {"fast": os.environ.get("WHISPER_FAST", "base.en"), "main": os.environ.get("WHISPER_MAIN", "small.en"),
         "careful": os.environ.get("WHISPER_CAREFUL", "large-v3-turbo"),
         "multi": os.environ.get("WHISPER_MULTI", "small"), "multifast": os.environ.get("WHISPER_MULTI_FAST", "base")}
CORE = ("fast", "main", "careful")
app = FastAPI()
models: dict = {}
locks = {k: threading.Lock() for k in NAMES}   # per model: a quick wake check never waits behind a long sentence


def load():
    for k in (*CORE, "multifast", "multi"):
        models[k] = WhisperModel(NAMES[k], device="cpu", compute_type="int8", cpu_threads=2 if k in ("fast", "multifast") else int(os.environ.get("THREADS", "4")))
        print("[ears] loaded", k, NAMES[k], flush=True)
        if k == CORE[-1]:
            print("[ears] models ready", flush=True)


threading.Thread(target=load, daemon=True).start()

# ---------- voice (text to speech, offline) ----------
VOICES = {"george": "bm_george", "lewis": "bm_lewis", "daniel": "bm_daniel", "fable": "bm_fable", "michael": "am_michael", "emma": "bf_emma"}
_tts = {}
tts_lock = threading.Lock()
_said = {}   # small cache of short phrases


def tts():
    if "k" not in _tts:
        from kokoro_onnx import Kokoro
        _tts["k"] = Kokoro("/srv/voices/kokoro-v1.0.int8.onnx", "/srv/voices/voices-v1.0.bin")
    return _tts["k"]


@app.post("/speak")
def speak(text: str = Form(...), voice: str = Form("george"), speed: float = Form(1.0)):
    """Jarvis' voice: British male, slightly low and crisp, returned as Ogg Opus (small, plays everywhere but old Safari) or MP3."""
    v = VOICES.get(voice, "bm_george")
    key = (text[:600], v, round(speed, 2))
    if key in _said:                       # "Yes, sir?", "Timer set." ... come back instantly
        return Response(_said[key], media_type="audio/mpeg", headers={"Cache-Control": "no-store"})
    # the whole piece (voice + effects + cache) under one lock: a request for a piece the brain is already making
    # waits for it and gets the cached copy instead of making it a second time
    with tts_lock:
        if key in _said:                   # made ahead of time by the brain while we waited
            return Response(_said[key], media_type="audio/mpeg", headers={"Cache-Control": "no-store"})
        audio, sr = tts().create(text[:600], voice=v, speed=max(0.7, min(1.4, speed)), lang="en-gb" if v.startswith("b") else "en-us")
        pcm = (np.clip(audio, -1, 1) * 32767).astype(np.int16).tobytes()
        # a touch of "suit speaker": light high-pass, presence boost and short room echo
        out = subprocess.run(["ffmpeg", "-nostdin", "-loglevel", "error", "-f", "s16le", "-ar", str(sr), "-ac", "1", "-i", "-",
                              "-af", "highpass=f=90,equalizer=f=3200:t=q:w=1.2:g=3,aecho=0.8:0.5:22:0.12,volume=1.5,alimiter=limit=0.95",
                              "-c:a", "libmp3lame", "-b:a", "96k", "-f", "mp3", "-"], input=pcm, capture_output=True, timeout=60).stdout
        if len(text) <= 120 and out:
            if len(_said) > 300:
                _said.pop(next(iter(_said)))
            _said[key] = out
    return Response(out, media_type="audio/mpeg", headers={"Cache-Control": "no-store"})


# ---------- voice ID (speaker embedding: WeSpeaker ResNet34 on VoxCeleb, via sherpa-onnx; ~0.1 s per clip) ----------
_spk = {}
spk_lock = threading.Lock()


def speaker():
    if "x" not in _spk:
        import sherpa_onnx as so
        _spk["x"] = so.SpeakerEmbeddingExtractor(so.SpeakerEmbeddingExtractorConfig(model="/srv/voices/speaker.onnx", num_threads=2))
    return _spk["x"]


def pcm16k(path):
    pcm = subprocess.run(["ffmpeg", "-nostdin", "-loglevel", "error", "-i", path, "-f", "s16le", "-ac", "1", "-ar", "16000", "-"],
                         capture_output=True, timeout=60).stdout
    return np.frombuffer(pcm, np.int16).astype(np.float32) / 32768.0


@app.post("/voiceprint")
def voiceprint(audio: UploadFile = File(...)):
    """Who is speaking: a 256-number voiceprint of the clip (only speech parts count: leading/trailing quiet is trimmed)."""
    with tempfile.NamedTemporaryFile(suffix=os.path.splitext(audio.filename or "a.webm")[1] or ".webm") as f:
        f.write(audio.file.read())
        f.flush()
        wav = pcm16k(f.name)
    if wav.size < 8000:
        return {"emb": None, "secs": 0}
    # trim quiet edges (20 ms frames, relative to the loudest part)
    fr = wav[: wav.size // 320 * 320].reshape(-1, 320)
    rms = np.sqrt((fr ** 2).mean(1))
    on = np.where(rms > max(rms.max() * 0.08, 1e-4))[0]
    if on.size:
        wav = wav[on[0] * 320:(on[-1] + 1) * 320]
    t = time.time()
    with spk_lock:
        x = speaker()
        st = x.create_stream()
        st.accept_waveform(16000, wav)
        st.input_finished()
        emb = x.compute(st)
    return {"emb": [round(float(v), 5) for v in emb], "secs": round(wav.size / 16000, 2), "ms": round((time.time() - t) * 1000)}


@app.get("/healthz")
def healthz():
    return {"ok": True, "ready": all(k in models for k in CORE), "multi": all(k in models for k in ("multi", "multifast")), "models": NAMES}


@app.post("/transcribe")
def transcribe(audio: UploadFile = File(...), prompt: str = Form(""), mode: str = Form("main"), language: str = Form("en"), vad: str = Form("1")):
    """vad=0: skip the silence filter (meeting partials: the client already cut the speech, saves ~0.1-0.2 s)."""
    mode = mode if mode in NAMES else "main"
    lang = (language or "en").strip().lower()[:2]
    lang = None if lang in ("au", "") else lang          # "auto": Whisper detects it (multilingual models only)
    if lang != "en" and mode in ("fast", "main"):         # the .en models only know English
        mode = "multifast" if mode == "fast" else "multi"
    m = models.get(mode) or (models.get("careful") if mode.startswith("multi") else None) or models.get("main")
    if m is None:
        return {"text": "", "error": "Speech model still loading"}
    with tempfile.NamedTemporaryFile(suffix=os.path.splitext(audio.filename or "a.webm")[1] or ".webm") as f:
        f.write(audio.file.read())
        f.flush()
        t = time.time()
        # decode with ffmpeg ourselves (PyAV's API changed under faster-whisper): 16 kHz mono float
        pcm = subprocess.run(["ffmpeg", "-nostdin", "-loglevel", "error", "-i", f.name, "-f", "s16le", "-ac", "1", "-ar", "16000", "-"],
                             capture_output=True, timeout=60).stdout
        wav = np.frombuffer(pcm, np.int16).astype(np.float32) / 32768.0
        if wav.size < 1600:
            return {"text": "", "seconds": 0, "audio_seconds": 0}
        with locks.get(mode, locks["main"]):  # one at a time per model
            segs, info = m.transcribe(wav, language=lang, beam_size=1 if mode != "careful" else 2, vad_filter=vad not in ("0", "false"),
                                      initial_prompt=prompt[:800] or None, condition_on_previous_text=False,
                                      without_timestamps=True)
            text = " ".join(s.text.strip() for s in segs).strip()
    return {"text": text, "mode": mode, "language": info.language, "seconds": round(time.time() - t, 2), "audio_seconds": round(info.duration, 2)}
