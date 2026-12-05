"""All language models Jarvis can use, behind one call. Jarvis keeps the conversation itself (table `turns`), so every
provider gets the same history: switching provider or model mid-conversation keeps the context, and when one fails
(rate limit, no credit, offline) the next one in the list answers.

Kinds:
  local   - Ollama on this server (offline, no permission needed)
  claude  - Claude Code CLI on the owner's subscription (setup-token)
  openai  - any OpenAI-compatible API: OpenAI, Gemini, Groq, OpenRouter, Mistral, Cerebras, GitHub Models, DeepSeek,
            Together, a LiteLLM / "free LLM" proxy... (base URL + key + model)"""
import json, os, re, time, uuid
import httpx
from . import claude
from .intents import SCHEMA

DATA = os.environ.get("JARVIS_DATA", "/data")
FILE = f"{DATA}/providers.json"
OLLAMA = os.environ.get("OLLAMA_URL", "http://mind:11434")
FREELLM = os.environ.get("FREELLM_URL", "http://freellm:3001/v1")
SETTINGS = f"{DATA}/ai_settings.json"


def settings():
    """use_claude: also use the Claude subscription (after the free models). ask_first: ask before any online AI."""
    try:
        return {"use_claude": False, "ask_first": False, "ai_first": True, **json.load(open(SETTINGS))}
    except (FileNotFoundError, ValueError):
        return {"use_claude": False, "ask_first": False, "ai_first": True}


def save_settings(d):
    cur = settings()
    cur.update({k: bool(v) for k, v in d.items() if k in ("use_claude", "ask_first", "ai_first")})
    json.dump(cur, open(SETTINGS, "w"))
    return cur
LOCAL_MODEL = os.environ.get("LOCAL_MODEL", "qwen3:1.7b")

PRESETS = {  # base URLs of popular OpenAI-compatible providers (the owner adds the key; models are listed from the API)
    "Gemini": "https://generativelanguage.googleapis.com/v1beta/openai",
    "Groq": "https://api.groq.com/openai/v1",
    "OpenRouter": "https://openrouter.ai/api/v1",
    "Mistral": "https://api.mistral.ai/v1",
    "Cerebras": "https://api.cerebras.ai/v1",
    "GitHub Models": "https://models.github.ai/inference",
    "OpenAI": "https://api.openai.com/v1",
    "DeepSeek": "https://api.deepseek.com/v1",
    "Together": "https://api.together.xyz/v1",
    "Custom": "",
}


def _default():
    return [dict(id="freellm", name="Free AI (FreeLLMAPI)", kind="openai", base=FREELLM, key=os.environ.get("FREELLM_API_KEY", ""), model="auto",
                 enabled=True, cloud=True, free=True),
            dict(id="local", name="MacBook (local model)", kind="local", model=LOCAL_MODEL, enabled=True, cloud=False),
            dict(id="claude", name="Claude (your subscription)", kind="claude", model="claude-haiku-5-5", enabled=claude.available(), cloud=True)]


def load():
    try:
        ps = json.load(open(FILE))
    except (FileNotFoundError, ValueError):
        ps = _default()
    have = {p["id"] for p in ps}
    ps = [p for p in _default() if p["id"] not in have and p["id"] == "freellm"] + ps + [p for p in _default() if p["id"] not in have and p["id"] != "freellm"]
    for p in ps:
        if p["id"] == "local":      # the local model now lives on the MacBook (LOCAL_MODEL), not on this server
            p["model"], p["name"] = LOCAL_MODEL, "MacBook (local model)"
    for p in ps:   # the unified key may arrive later through the environment
        if p["id"] == "freellm" and not p.get("key") and os.environ.get("FREELLM_API_KEY"):
            p["key"] = os.environ["FREELLM_API_KEY"]
    return ps


def save(ps):
    with open(FILE + ".tmp", "w") as f:
        json.dump(ps, f, indent=1)
    os.chmod(FILE + ".tmp", 0o600)
    os.replace(FILE + ".tmp", FILE)


def public():
    """Provider list for the settings screen: keys are never sent back, only their last 4 characters."""
    return [{**{k: v for k, v in p.items() if k != "key"}, "key_hint": ("…" + p["key"][-4:]) if p.get("key") else ""} for p in load()]


def upsert(d):
    ps = load()
    p = next((x for x in ps if x["id"] == d.get("id")), None)
    if not p:
        p = dict(id=uuid.uuid4().hex[:8], kind="openai", cloud=True, enabled=True)
        ps.append(p)
    for k in ("name", "base", "model", "enabled"):
        if k in d:
            p[k] = d[k]
    if d.get("key"):
        p["key"] = d["key"].strip()
    if d.get("preset") and not p.get("base"):
        p["base"] = PRESETS.get(d["preset"], "")
    if "order" in d:  # move to position
        ps.remove(p)
        ps.insert(max(0, min(len(ps), int(d["order"]))), p)
    save(ps)
    return p["id"]


def remove(pid):
    save([p for p in load() if p["id"] != pid or p["kind"] in ("local", "claude")])


def models(pid):
    p = next(x for x in load() if x["id"] == pid)
    if p["kind"] == "local":
        r = httpx.get(f"{OLLAMA}/api/tags", timeout=10).json()
        return [m["name"] for m in r.get("models", [])]
    if p["kind"] == "claude":
        return list(claude.MODELS)
    r = httpx.get(p["base"].rstrip("/") + "/models", headers={"Authorization": f'Bearer {p.get("key", "")}'}, timeout=15)
    r.raise_for_status()
    return sorted(m["id"] for m in r.json().get("data", []))


CLOUD_NOTE = ("\nYou are the online model: when the question needs knowledge, answer it yourself with intent chat (a short spoken reply, "
              "up to 4 sentences). JSON keys: intent, q, dev, period, text, n, unit, reply.")


def _json(text):
    text = re.sub(r"<think>.*?</think>", "", text or "", flags=re.S).strip()
    if text.startswith("```"):
        text = text.split("\n", 1)[1].rsplit("```", 1)[0]
    s, e = text.find("{"), text.rfind("}")
    return json.loads(text[s:e + 1]) if s >= 0 else {"reply": text}


def chat(p, system, messages, timeout=60):
    """One model call. messages = [{role, content}] (same for every provider). Returns parsed JSON dict."""
    if p["kind"] == "local":
        r = httpx.post(f"{OLLAMA}/api/chat", timeout=timeout, json=dict(
            model=p.get("model") or LOCAL_MODEL, stream=False, format=SCHEMA, think=False, keep_alive="5m",   # unload soon: the MacBook runs on battery
            options=dict(temperature=0.2, num_ctx=4096, num_predict=160),
            messages=[{"role": "system", "content": system}] + messages))
        r.raise_for_status()
        return _json(r.json()["message"]["content"])
    if p["kind"] == "claude":
        convo = "\n".join(f'{"Owner" if m["role"] == "user" else "Jarvis"}: {m["content"]}' for m in messages)
        return claude.run(f"{system}\n\nConversation so far:\n{convo}\n\nAnswer for Jarvis' next turn (if it needs the web, you may "
                          "still answer from your own knowledge in reply with intent chat).", model=p.get("model") or "claude-haiku-5-5", schema=SCHEMA, timeout=timeout)
    r = httpx.post(p["base"].rstrip("/") + "/chat/completions", timeout=timeout, headers={"Authorization": f'Bearer {p.get("key", "")}'},
                   json=dict(model=p["model"], temperature=0.3, max_tokens=500, messages=[{"role": "system", "content": system + CLOUD_NOTE}] + messages,
                             response_format={"type": "json_object"}))
    if r.status_code == 400 and "response_format" in r.text:  # provider without JSON mode
        r = httpx.post(p["base"].rstrip("/") + "/chat/completions", timeout=timeout, headers={"Authorization": f'Bearer {p.get("key", "")}'},
                       json=dict(model=p["model"], temperature=0.3, max_tokens=500, messages=[{"role": "system", "content": system + CLOUD_NOTE}] + messages))
    r.raise_for_status()
    return _json(r.json()["choices"][0]["message"]["content"])


def chain(prefer=None):
    """Who answers, in order: online models with a key (FreeLLMAPI first), Claude only if switched on, then the offline model."""
    st = settings()
    ps = load()
    online = [p for p in ps if p.get("enabled") and p["kind"] == "openai" and p.get("key") and p.get("model")]
    if prefer:
        online.sort(key=lambda p: p["id"] != prefer)
    claude_ = [p for p in ps if p["kind"] == "claude" and st["use_claude"] and claude.available()]
    local = [p for p in ps if p["kind"] == "local" and p.get("enabled")]
    return online + claude_ + local


def ask_chain(system, messages, prefer=None, skip_online=False):
    """Same conversation to each model in turn until one answers. Returns (answer, provider)."""
    last = RuntimeError("No AI available")
    for p in chain(prefer):
        if skip_online and p.get("cloud"):
            continue
        try:
            t = time.time()
            d = chat(p, system, messages, timeout=25 if p.get("cloud") else 60)
            d["_ms"] = int((time.time() - t) * 1000)
            d["_cloud"] = bool(p.get("cloud"))
            return d, p["name"]
        except Exception as e:
            last = e
    raise last


def ask(system, messages, cloud: bool, prefer: str | None = None):
    """Try providers in order (local only, or cloud ones). Returns (answer_dict, provider_name) or raises the last error."""
    ps = [p for p in load() if p.get("enabled") and bool(p.get("cloud")) == cloud and (p["kind"] != "openai" or (p.get("key") and p.get("model")))]
    if prefer:
        ps.sort(key=lambda p: p["id"] != prefer)
    last = RuntimeError("No AI provider set up" + (" (add one in Settings)" if cloud else ""))
    for p in ps:
        try:
            t = time.time()
            d = chat(p, system, messages)
            d["_ms"] = int((time.time() - t) * 1000)
            return d, p["name"]
        except Exception as e:
            last = e
    raise last


# ---------------- Agent: online models with tools ----------------
SMART_HINT = re.compile(r"\b(why|how (do|does|did|can|to|much|many)|explain|what (is|are|was|were) (a|an|the)\b|who (is|was|were)|tell me about|compare|difference|history of|meaning|plan|write|draft|summari[sz]e|translate|recipe|news|latest|price|score|recommend|suggest|advice|idea|help me)\b", re.I)


def word(question, result, system="", timeout=5):
    """Fast lane: one short call to the fast model that turns a command's result into a natural spoken reply. None on failure."""
    p = next((x for x in load() if x["id"] == "freellm" and x.get("key") and x.get("enabled")), None)
    if not p or not result:
        return None
    msgs = [
        {"role": "system", "content": system + "\nYou are JARVIS speaking directly TO the owner (say 'you', call him sir; never describe what he asked). Reply in 1-2 short natural spoken "
                                      "sentences (never start with an acknowledgement like On it or Certainly) based ONLY on the result below; keep every number and name right, summarise lists to what matters, "
                                      "no markdown, no lists, no URLs. /no_think"},
        {"role": "user", "content": f"He said: {question}\nResult: {result[:1500]}"}]
    out = race(msgs, timeout=timeout, max_tokens=300, temperature=0.5,
               ok=lambda o: bool(re.search(r"[A-Za-z]", o) and re.search(r"[.!?)\"'’]\s*$", o)
                                 and not re.match(r"(?i)\s*(he|the owner|the user|sir) (asked|said|wants|is asking|was asking)\b", o)))
    if out:
        return out
    deadline = time.time() + 1.5     # the old sequential list only as a short last try
    for model in FAST_WORDING:
        left = deadline - time.time()
        if left < 0.5:
            break
        try:
            r = httpx.post(FREELLM + "/chat/completions", headers={"Authorization": f'Bearer {p["key"]}'},
                           json=dict(model=model, max_tokens=300, temperature=0.5, messages=msgs),
                           timeout=httpx.Timeout(min(left, 3.5), connect=2))
            if r.status_code >= 400:
                continue
            out = _clean(r.json()["choices"][0]["message"].get("content"))
        except Exception:
            continue
        # cut off mid-sentence, or reasoning instead of an answer: try the next model
        if out and not LEAK.search(out) and re.search(r"[A-Za-z]", out) and re.search(r"[.!?)\"'’]\s*$", out):
            return out
    return None


FAST_WORDING = ("gpt-oss-20b", "llama-4-scout", "auto:jarvis-fast")
# measured 2026-11-17 over 3 days in FreeLLMAPI: these answer in 0.6-1.7 s with (near) 100 % success
# probe 2026-11-17 17:30: command-r7b 1.2 s and gemini-3.1-flash-lite 2.2 s clean; nemotron "thinks out loud" (rejected
# by LEAK), cf gpt-oss-20b timed out, llama-4-scout rate-limited -> all five are asked at once, first clean answer wins
RACE = ("command-r7b-12-2024", "gemini-3.1-flash-lite", "@cf/meta/llama-4-scout-17b-16e-instruct",
        "nvidia/nemotron-3.5-lightning:free", "@cf/openai/gpt-oss-20b")


def race(msgs, timeout=6.0, max_tokens=300, temperature=0.3, ok=None, models=RACE, width=5, with_model=False):
    """Ask several fast models AT ONCE and return the first good answer (text). Two rounds: the first `width`
    models, then the rest if none of them answered usefully. None on failure. with_model: (text, model) / (None, "")."""
    import concurrent.futures as cf
    p = next((x for x in load() if x["id"] == "freellm" and x.get("key") and x.get("enabled")), None)
    if not p:
        return (None, "") if with_model else None
    deadline = time.time() + timeout

    def one(model):
        left = deadline - time.time()
        if left < 0.4:
            return None
        try:
            r = httpx.post(FREELLM + "/chat/completions", headers={"Authorization": f'Bearer {p["key"]}'},
                           json=dict(model=model, max_tokens=max_tokens, temperature=temperature, messages=msgs),
                           timeout=httpx.Timeout(left, connect=2))
            if r.status_code >= 400:
                return None
            out = _clean(r.json()["choices"][0]["message"].get("content") or "").strip()
            return (out, model) if out and not LEAK.search(out) and (ok is None or ok(out)) else None
        except Exception:
            return None

    for batch in (models[:width], models[width:]):
        if not batch or time.time() > deadline - 0.5:
            break
        ex = cf.ThreadPoolExecutor(len(batch))
        futs = [ex.submit(one, m) for m in batch]
        try:
            for f in cf.as_completed(futs, timeout=max(0.1, deadline - time.time())):
                out = f.result()
                if out:
                    return out if with_model else out[0]
        except cf.TimeoutError:
            pass
        finally:
            ex.shutdown(wait=False, cancel_futures=True)
    return (None, "") if with_model else None

LANG_NAMES = {"de": "German", "en": "English", "fr": "French", "es": "Spanish", "it": "Italian", "nl": "Dutch", "hi": "Hindi",
              "gu": "Gujarati", "tr": "Turkish", "pl": "Polish", "ru": "Russian", "ar": "Arabic", "pt": "Portuguese"}


def local_text(system, user, timeout=60, max_tokens=700):
    """Plain-text answer from the MacBook's model (only used when it's awake; it unloads 5 min after the last use so the
    Mac can idle and sleep). None when the Mac is asleep / unreachable."""
    try:
        r = httpx.post(f"{OLLAMA}/api/chat", timeout=httpx.Timeout(timeout, connect=2.5), json=dict(
            model=LOCAL_MODEL, stream=False, think=False, keep_alive="5m",
            options=dict(temperature=0.3, num_predict=max_tokens),
            messages=[{"role": "system", "content": system}, {"role": "user", "content": user}]))
        r.raise_for_status()
        out = _clean(r.json()["message"]["content"]).strip()
        return out or None
    except Exception:
        return None


def call_suggest(context, src="de", dst="en", timeout=6.0, notes=""):
    """Live call: 2 short replies the owner could say next, in the other person's language with the meaning in his.
    context = [{"de": what they said, "en": translation}, ...] (oldest first). [] on failure."""
    p = next((x for x in load() if x["id"] == "freellm" and x.get("key") and x.get("enabled")), None)
    if not p or not context:
        return []
    # the fast streaming racer first (stats-ranked models); the old wide race + the MacBook only if it got nothing
    norm = [dict(src=c.get("src") or c.get("de", ""), dst=c.get("dst") or c.get("en", "")) for c in context]
    fast = [e["reply"] for e in suggest_stream(norm, src, dst, notes, min(timeout, 5.0)) if "reply" in e]
    if fast:
        return fast[:2]
    s_name, d_name = LANG_NAMES.get(src[:2], src), LANG_NAMES.get(dst[:2], dst)
    convo = "\n".join(f"Them: {c.get('src') or c.get('de', '')}  ({c.get('dst') or c.get('en', '')})" for c in list(context)[-8:])
    msgs = [
        {"role": "system", "content": f"You help the owner during a live phone call. The other person speaks {s_name}; the owner reads your "
                                      f"suggestions and says one of them. Suggest 2 short, natural, polite replies he could say next, in simple "
                                      f"{s_name} (easy to pronounce, max ~12 words), each with its {d_name} meaning. Make the two different "
                                      "(e.g. one answer/agreement, one question or asking to repeat/slow down when unclear). "
                                      f'Reply ONLY with JSON: {{"replies":[{{"say":"...","meaning":"..."}},{{"say":"...","meaning":"..."}}]}} /no_think'},
        {"role": "user", "content": (f"The owner's notes about this call (who, topic, goals) - use them:\n{notes[:2000]}\n\n" if notes else "")
                                    + f"The call so far (only their side is heard):\n{convo}"}]
    def good(o):
        try:
            d = _json(o)
            return bool([x for x in (d.get("replies") or []) if isinstance(x, dict) and x.get("say")])
        except Exception:
            return False
    out = race(msgs, timeout=timeout, max_tokens=300, temperature=0.4, ok=good)
    if not out:   # all free models busy: the MacBook's model, if it's awake
        o = local_text(msgs[0]["content"], msgs[1]["content"], timeout=10, max_tokens=300)
        out = o if o and good(o) else None
    if out:
        d = _json(out)
        return [dict(say=str(x.get("say", "")).strip(), meaning=str(x.get("meaning", "")).strip())
                for x in (d.get("replies") or []) if isinstance(x, dict) and x.get("say")][:2]
    return []


# ---------------------------------------------------------------------------------------------------------------- fast suggestions
# Meeting / call suggestions must be FAST (owner 2026-11-21: lowest possible time). Measured 2026-11-21 from the brain with
# the suggestion prompt, streaming, max_tokens 120: gemini-3.5-flash-lite first token 0.54 s / done 0.71 s (6/6 ok),
# gemini-flash-lite 0.60 / 0.73 s (6/6), llama-3.1-8b 1.0 s (5/6); the old RACE models hit FreeLLM's per-route rate
# limits after a short burst (HTTP 429, ~8 min cooldown), llama-4-scout's stream broke the JSON. So: rolling per-model
# latency / success stats, the currently fastest 2 are asked at once (a failing one is replaced at once by the next) (plus now and then one other to keep its stats
# fresh), streamed, and each reply is passed on the moment its JSON object is complete.
SUGGEST_POOL = ["gemini-3.5-flash-lite", "gemini-flash-lite", "llama-3.1-8b", "gemini-3.1-flash-lite", "command-r7b-12-2024",
                "@cf/meta/llama-4-scout-17b-16e-instruct", "nvidia/nemotron-3.5-lightning:free", "@cf/openai/gpt-oss-20b"]
SUGGEST_STATS = {}           # model -> {"runs": [(ok, total_s, first_reply_s, at)], "cool": until_ts}
_SUGGEST_HTTP = {}
_REPLY_RE = re.compile(r'\{\s*"say"\s*:\s*"((?:[^"\\]|\\.)*)"\s*,\s*"meaning"\s*:\s*"((?:[^"\\]|\\.)*)"\s*\}')


def _suggest_client():
    c = _SUGGEST_HTTP.get("c")
    if c is None:
        c = _SUGGEST_HTTP["c"] = httpx.Client(timeout=httpx.Timeout(10, connect=2),
                                              limits=httpx.Limits(max_keepalive_connections=16, max_connections=32, keepalive_expiry=300))
    return c


def _note(model, ok, total, first=None, cool=0.0):
    st = SUGGEST_STATS.setdefault(model, {"runs": [], "cool": 0.0})
    st["runs"] = (st["runs"] + [(bool(ok), float(total), first, time.time())])[-20:]
    if cool:
        st["cool"] = time.time() + cool


def _score(model):
    """Lower = better: median time to the first reply of the last good runs, + a penalty per recent failure."""
    st = SUGGEST_STATS.get(model)
    if not st or not st["runs"]:
        return 1.5 + SUGGEST_POOL.index(model) * 0.05 if model in SUGGEST_POOL else 3.0      # unknown: measured order
    if st["cool"] > time.time():
        return 99.0
    runs = st["runs"][-10:]
    good = sorted(r[2] or r[1] for r in runs if r[0])
    fails = sum(1 for r in runs if not r[0])
    med = good[len(good) // 2] if good else 4.0
    return med + fails * 0.6


def suggest_stats():
    out = []
    for m in SUGGEST_POOL:
        st = SUGGEST_STATS.get(m) or {"runs": [], "cool": 0}
        runs = st["runs"]
        good = sorted(r[2] or r[1] for r in runs if r[0])
        out.append(dict(model=m, score=round(_score(m), 2), runs=len(runs), ok=len(good),
                        median=round(good[len(good) // 2], 2) if good else None, cooling=max(0, int(st["cool"] - time.time()))))
    return sorted(out, key=lambda x: x["score"])


def _unesc(s):
    try:
        return json.loads('"' + s + '"')
    except Exception:
        return s


def suggest_stream(context, src="de", dst="en", notes="", timeout=6.0, width=2):
    """Generator of events for live suggestions: {"reply": {say, meaning}, "model", "ms"} as soon as each reply is complete
    (first model to finish its first reply wins; the others are dropped), then {"done": True, "ms", "model"}."""
    import queue, threading, random as _r
    p = next((x for x in load() if x["id"] == "freellm" and x.get("key") and x.get("enabled")), None)
    t0 = time.time()
    if not p or not context:
        yield {"done": True, "ms": 0, "model": "", "error": "no free models" if not p else "no context"}
        return
    s_name, d_name = LANG_NAMES.get(src[:2], "the same language they speak" if src[:2] in ("au", "") else src), LANG_NAMES.get(dst[:2], dst)
    convo = "\n".join(f"Them: {c.get('src') or ''}" + (f"  ({c.get('dst')})" if c.get('dst') and c.get('dst') != c.get('src') else "")
                      for c in list(context)[-6:])
    msgs = [{"role": "system", "content": f"Live meeting helper. They speak {s_name}; the owner reads your suggestions and says one. "
                                          f"Give 2 short natural replies to the LAST line (simple {s_name}, max 12 words) with the {d_name} meaning, "
                                          "different from each other (e.g. an answer, a question). ONLY JSON: "
                                          '{"replies":[{"say":"...","meaning":"..."},{"say":"...","meaning":"..."}]}'},
            {"role": "user", "content": (f"Owner's notes (who, topic, goals):\n{notes[:1500]}\n\n" if notes else "") + convo}]
    ranked = sorted(SUGGEST_POOL, key=_score)
    pick = [m for m in ranked if _score(m) < 90][:width]
    rest = [m for m in ranked if m not in pick and _score(m) < 90]
    if rest and _r.random() < 0.25:                 # keep the others' stats fresh now and then
        pick.append(_r.choice(rest))
    if not pick:
        pick = ranked[:width]
    q = queue.Queue()
    winner = {"m": None}
    stop = threading.Event()
    c = _suggest_client()

    def one(model):
        out, sent, first = "", 0, None
        try:
            with c.stream("POST", FREELLM + "/chat/completions", headers={"Authorization": f'Bearer {p["key"]}'},
                          json=dict(model=model, max_tokens=120, temperature=0.4, stream=True, messages=msgs),
                          timeout=httpx.Timeout(timeout, connect=2)) as r:
                if r.status_code >= 400:
                    cool = 0.0
                    if r.status_code == 429:
                        cool = 120.0
                        try:
                            r.read(); at = (r.json().get("error") or {}).get("retryAtMs")
                            if at:
                                cool = max(30.0, min(900.0, at / 1000 - time.time()))
                        except Exception:
                            pass
                    elif r.status_code in (404, 503):
                        cool = 300.0
                    _note(model, False, time.time() - t0, cool=cool)
                    q.put(("fail", model, None))
                    return
                for line in r.iter_lines():
                    if stop.is_set() and winner["m"] != model:
                        break
                    if not line.startswith("data:"):
                        continue
                    d = line[5:].strip()
                    if d == "[DONE]":
                        break
                    try:
                        out += json.loads(d)["choices"][0]["delta"].get("content") or ""
                    except Exception:
                        continue
                    found = _REPLY_RE.findall(out)
                    while sent < min(2, len(found)):
                        if first is None:
                            first = time.time() - t0
                        q.put(("reply", model, (_unesc(found[sent][0]).strip(), _unesc(found[sent][1]).strip())))
                        sent += 1
                    if sent >= 2:
                        break
            if sent == 0 and out:                 # a whole answer that the incremental pattern missed (other key order...)
                try:
                    d2 = _json(_clean(out))
                    for x in (d2.get("replies") or [])[:2]:
                        if isinstance(x, dict) and x.get("say"):
                            if first is None:
                                first = time.time() - t0
                            q.put(("reply", model, (str(x["say"]).strip(), str(x.get("meaning", "")).strip())))
                            sent += 1
                except Exception:
                    pass
            lost = stop.is_set() and winner["m"] not in (None, model)
            if not lost or sent > 0:          # dropped because another model was faster: no verdict on this one
                _note(model, sent > 0, time.time() - t0, first)
        except Exception as e:
            if not stop.is_set():
                _note(model, False, time.time() - t0, cool=20.0 if "timed out" not in str(e).lower() else 0.0)
        q.put(("end", model, None))

    for m in pick:
        threading.Thread(target=one, args=(m,), daemon=True).start()
    ended, got, deadline = 0, 0, t0 + timeout + 0.5
    try:
        while ended < len(pick) and got < 2:
            try:
                kind, model, val = q.get(timeout=max(0.05, deadline - time.time()))
            except queue.Empty:
                break
            if kind in ("end", "fail"):
                ended += 1
                if winner["m"] == model:
                    break
                spare = [m for m in rest if m not in pick]
                if winner["m"] is None and spare and time.time() < deadline - 1.5:    # quick 429 / error: the next fastest steps in
                    pick.append(spare[0])
                    threading.Thread(target=one, args=(spare[0],), daemon=True).start()
                continue
            if winner["m"] is None:
                winner["m"] = model
                stop.set()
            if model != winner["m"]:
                continue
            got += 1
            yield {"reply": {"say": val[0], "meaning": val[1]}, "model": model, "ms": int((time.time() - t0) * 1000)}
    finally:
        stop.set()
    yield {"done": True, "ms": int((time.time() - t0) * 1000), "model": winner["m"] or "", "asked": pick}


def suggest_warm():
    """Meeting start: open the keep-alive connection to FreeLLM (no request to any model)."""
    try:
        _suggest_client().get(FREELLM.rsplit("/v1", 1)[0] + "/health", timeout=2)
    except Exception:
        pass
    return suggest_stats()


# vision-capable free models, fastest first (measured 2026-11-21 with a phone-sized picture: gemini lite ~2.5 s, qwen VL ~1.8 s;
# command-a-vision answered about a different picture -> not used)
VISION = ("gemini-3.5-flash-lite", "gemini-flash-lite", "qwen2.5-vl-72b", "gemini-3.5-flash", "gemini-3-flash-preview", "gemini-2.5-flash")


def meeting_chat(question, notes="", captions=(), history=(), timeout=20.0, images=(), what="", with_model=False):
    """Meeting assistant (laptop when Claude there can't be used; phone always): answer the owner's question about the
    meeting (his notes + what the others said so far + earlier Q&A of this meeting), optionally about screenshots of
    his screen (images = base64 JPEG/PNG or data URLs; sent to vision models). Plain text / markdown, None on failure."""
    convo = "\n".join(str(c)[:400] for c in list(captions)[-60:])
    msgs = [{"role": "system", "content": "You are the owner's private assistant during a live online meeting. You see his notes about the "
                                          "meeting and a live transcript of what the OTHER people said (translated). Answer his question briefly "
                                          "and practically (markdown allowed). If he asks what to say, give the exact words in their language "
                                          "plus the meaning." + (" He also sent a screenshot of his phone screen (the meeting app, a shared "
                                          "slide, a document or a chat): read it carefully and use what is on it." if images else "") + " /no_think"}]
    for q, a in list(history)[-6:]:
        msgs += [{"role": "user", "content": str(q)[:1500]}, {"role": "assistant", "content": str(a)[:3000]}]
    if images and not (question or "").strip():
        question = ("This is a part of my screen. " if what == "crop" else "This is my screen right now. ") + \
                   "What is it about, and what should I say or do (if it is a question or task, answer / solve it)?"
    text = (f"My notes:\n{notes[:3000]}\n\n" if notes else "") + (f"Transcript so far:\n{convo}\n\n" if convo else "") + f"My question: {question[:3000]}"
    if images:
        parts = [{"type": "text", "text": text}]
        for im in list(images)[:4]:
            im = str(im)
            url = im if im.startswith("data:image/") else "data:image/jpeg;base64," + im
            parts.append({"type": "image_url", "image_url": {"url": url}})
        msgs.append({"role": "user", "content": parts})
        out, model = race(msgs, timeout=max(timeout, 35.0), max_tokens=1200, temperature=0.3, models=VISION, width=3, with_model=True)
    else:
        msgs.append({"role": "user", "content": text})
        out, model = race(msgs, timeout=timeout, max_tokens=900, temperature=0.4, with_model=True)
        if not out:
            out = local_text(msgs[0]["content"], msgs[-1]["content"], timeout=30, max_tokens=900) or None
            model = "MacBook" if out else ""
    return (out, model) if with_model else out


def translate(text, src="de", dst="en", context=(), timeout=4.0):
    """Call translate: one spoken sentence (from the phone's offline speech recognition, so it may have mistakes)
    -> natural translation. Earlier sentences of the call are context only. None on failure (phone keeps its offline draft)."""
    text = (text or "").strip()[:600]
    if not text:
        return None
    # owner 2026-11-21: meeting translate uses only German / English / Hindi (source may be "auto" among these; target is one of them)
    s2, d2 = (src or "")[:2].lower(), (dst or "")[:2].lower()
    src = s2 if s2 in ("de", "en", "hi") else "au"
    dst = d2 if d2 in ("de", "en", "hi") else "en"
    # 1) Google Translate's web endpoint: ~0.5 s, good quality, no key, no rate limit seen (2026-11-17)
    try:
        r = httpx.get("https://translate.googleapis.com/translate_a/single", timeout=min(timeout, 2.5),
                      params=dict(client="gtx", sl="auto" if src[:2] in ("au", "") else src[:2], tl=dst[:2], dt="t", q=text))
        if r.status_code == 200:
            out = "".join(x[0] for x in r.json()[0] if x and x[0]).strip()
            if out:
                return out
    except Exception:
        pass
    # 2) the fast AI models (free tier, often rate-limited)
    p = next((x for x in load() if x["id"] == "freellm" and x.get("key") and x.get("enabled")), None)
    if not p:
        return None
    s_name, d_name = LANG_NAMES.get(src[:2], src), LANG_NAMES.get(dst[:2], dst)
    ctx = "\n".join(c[:300] for c in list(context)[-3:])
    msgs = [
        {"role": "system", "content": f"You translate a live phone call from {s_name} into {d_name}. The {s_name} text comes from speech "
                                      f"recognition, so fix obvious mishearings using the context. Output ONLY the {d_name} translation of the "
                                      "new sentence: natural, short, no quotes, no notes, no explanations. /no_think"},
        {"role": "user", "content": (f"Earlier in the call:\n{ctx}\n\n" if ctx else "") + f"New sentence: {text}"}]
    return race(msgs, timeout=max(2.0, timeout), max_tokens=200, temperature=0.1, ok=lambda o: len(o) < 4 * len(text) + 40)



def profile_for(text: str) -> str:
    """Routing: quick device/music requests go to the fast chain, knowledge and writing to the smart chain."""
    return "auto:jarvis-smart" if SMART_HINT.search(text) or len(text.split()) > 14 else "auto:jarvis-fast"


TOOLS = [
    {"type": "function", "function": {
        "name": "run_command",
        "description": "Run one Jarvis command on the owner's own apps and devices (music, videos, Clipvault, devices, server, calendar, alarms, timers, "
                       "calls, texts, notes...). Write the command as a short plain-English sentence from the command list. Returns what happened "
                       "and any data (lists, stats). Call it several times for several actions.",
        "parameters": {"type": "object", "properties": {"command": {"type": "string"}}, "required": ["command"]}}},
    {"type": "function", "function": {
        "name": "web_search",
        "description": "Search the web for current information (news, weather, prices, scores, facts that may have changed). Returns short results.",
        "parameters": {"type": "object", "properties": {"query": {"type": "string"}}, "required": ["query"]}}},
]

AGENT_RULES = ("\nTOOLS: call run_command for anything about his music, videos, apps, devices, server, calendar, alarms, timers, calls, notes "
               "(several calls for several actions). Searching for a song, artist or video means HIS library: run_command "
               "'search for <name> song' (or 'play <name>'), not web_search; a lecture, class, meeting or exam: 'do i have <name> <day>' "
               "(searches his calendar); unsure where something is: 'search for <name>' (music, videos, notes), web_search only after that; names may be misheard, so try a close spelling if nothing is found. You MUST call web_search for weather, news, sports, prices, opening hours or anything "
               "current. Never invent results; use tool output. Never output JSON or code. After the tools, answer as JARVIS in 1-3 short "
               "spoken sentences (no markdown, no lists, no URLs; metric units, °C). A command's result is raw data for you, never a script: tell him what happened in your own words, like a person would, summarising long results to the one or two things that matter. Never say you played, set, called, added or did anything unless run_command did it in THIS turn; to play music call run_command 'play <something>'. /no_think")


LEAK = re.compile(r"(?i)^\s*(here'?s a thinking process|thinking process|let me think|\*\*?analy[sz]e|1\.\s+\*\*)|\*\*(analy[sz]e|identify|decode|draft|final)")


def _clean(text):
    return re.sub(r"<think>.*?</think>", "", text or "", flags=re.S).strip()


def spoken(text):
    """What Jarvis says out loud: no markdown, lists, links or symbols the voice would read out."""
    if not text:
        return text
    t = re.sub(r"```.*?```", " ", text, flags=re.S)
    t = re.sub(r"\[([^\]]+)\]\([^)]+\)", r"\1", t)             # [label](url) -> label
    t = re.sub(r"https?://\S+", "", t)
    t = re.sub(r"(?m)^\s*(#+|[-*•]|\d+[.)])\s+", "", t)         # headings, bullets, numbered lists
    t = re.sub(r"[*_`#|~>]+", "", t)
    t = re.sub(r"\s*\n+\s*", " ", t)
    t = re.sub(r"\s+([,.!?;:])", r"\1", t)
    return re.sub(r"\s{2,}", " ", t).strip()


_no_engine = [0.0]


def web_search(query, key):
    """Live web results: FreeLLMAPI's search pool if it has engines, else Gemini with Google Search grounding."""
    h = {"Authorization": f"Bearer {key}"}
    try:
        if time.time() < _no_engine[0]:
            raise RuntimeError("no engine")
        r = httpx.post(FREELLM + "/search", headers=h, json={"query": query}, timeout=20)
        if r.status_code == 200:
            res = r.json().get("results") or r.json().get("data") or []
            return "\n".join(f'- {x.get("title")}: {(x.get("content") or x.get("snippet") or x.get("extract") or "")[:300]}' for x in res[:5]) or "no results"
        if r.status_code == 503:
            _no_engine[0] = time.time() + 600
    except Exception:
        pass
    try:   # Keenable's free keyless search (1,000 searches an hour per IP), used when FreeLLMAPI has no engine ready
        r = httpx.post("https://api.keenable.ai/v1/search/public", headers={"X-Keenable-Title": "jarvis"},
                       json={"query": query, "max_results": 5}, timeout=20)
        if r.status_code == 200 and r.json().get("results"):
            return "\n".join(f'- {x.get("title")}: {(x.get("snippet") or x.get("description") or "")[:400]}' for x in r.json()["results"][:5])
    except Exception:
        pass
    for model in ("gemini-3.8-flash", "gemini-3.7-flash", "gemini-3.6-flash", "gemini-3.5-flash", "gemini-2.5-flash", "gemini-3.5-flash-lite"):
        try:   # Gemini answers with Google Search grounding
            r = httpx.post(FREELLM + "/chat/completions", headers=h, timeout=30, json=dict(
                model=model, max_tokens=400, messages=[{"role": "user", "content": f"Search the web and answer briefly with facts: {query}"}],
                tools=[{"type": "function", "function": {"name": "google_search", "parameters": {}}}]))
            if r.status_code == 200:
                ans = _clean(r.json()["choices"][0]["message"].get("content"))
                if ans:
                    return ans
        except Exception:
            continue
    return "Web search is unavailable right now (no search key, or the free search quota is used up)."


def agent(system, messages, run_command, session, profile, max_steps=4):
    user = (messages[-1].get("content") or "").lower() if messages else ""
    """One conversation turn with tools through FreeLLMAPI. run_command(cmd) -> (text_for_model, jarvis_output_dict).
    Returns (spoken_reply, [jarvis outputs], routed_via). Sticky per session (X-Session-Id), context handoff on model switch."""
    p = next((x for x in load() if x["id"] == "freellm" and x.get("key") and x.get("enabled")), None)
    if not p:
        raise RuntimeError("FreeLLMAPI not set up")
    # sticky for 10 minutes, then the profile's fastest model gets picked again (the whole conversation is sent every time,
    # so a model switch never loses context; a long pin kept slow models in use)
    h = {"Authorization": f'Bearer {p["key"]}', "X-Session-Id": f"{session}-{int(time.time() // 600)}"}
    import datetime as _dt
    today = _dt.datetime.now().strftime("%A %d %B %Y, %H:%M")
    msgs = [{"role": "system", "content": system + AGENT_RULES + f"\nToday is {today}. Your training data is older: for any result, "
             "winner, score, price, release or news, call web_search first; never say something has not happened yet without searching."}] + messages
    outputs, via = [], None
    for step in range(max_steps):
        body = dict(messages=msgs, tools=TOOLS, tool_choice="auto", max_tokens=500, temperature=0.4)
        # out of quota on one chain? the other chain, then the whole free pool
        order = [profile] + [x for x in ("auto:jarvis-fast", "auto:jarvis-smart", "auto") if x != profile]
        r = None
        for prof in order:
            try:
                # a model that hangs: give up after 10 s and use the next profile (fast answers matter more than the smart one)
                r = httpx.post(FREELLM + "/chat/completions", headers=h, json=dict(body, model=prof), timeout=httpx.Timeout(10 if prof != order[-1] else 25, connect=5))
            except httpx.TimeoutException:
                continue
            if r.status_code < 400:
                profile = prof
                break
        if r is None:
            raise RuntimeError("free AI timed out")
        r.raise_for_status()
        via = r.headers.get("x-routed-via") or via
        m = r.json()["choices"][0]["message"]
        calls = m.get("tool_calls") or []
        if not calls:
            reply = _clean(m.get("content"))
            if LEAK.search(reply) and step < max_steps - 1:
                msgs.append({"role": "assistant", "content": reply[:1500]})
                msgs.append({"role": "user", "content": "That was your private reasoning. Now say only your final spoken reply to me: 1-3 short natural sentences, no lists, no markdown."})
                continue
            if LEAK.search(reply):
                reply = ""
            if not re.search(r"[A-Za-z0-9]", reply) or reply.lstrip().startswith(("{", "```")):
                reply = ""     # "." or JSON instead of an answer: let the caller fall back
            return reply, outputs, via
        msgs.append({"role": "assistant", "content": m.get("content") or "", "tool_calls": calls})
        for c in calls:
            fn = c.get("function", {})
            try:
                args = json.loads(fn.get("arguments") or "{}")
            except ValueError:
                args = {}
            if fn.get("name") == "run_command":
                text, out = run_command(str(args.get("command", "")))
                if out:
                    outputs.append(out)
                    if out.get("native"):   # a device action on this device: the page runs it and speaks the result
                        return "", outputs, via
            elif fn.get("name") == "web_search":
                text = web_search(str(args.get("query", "")), p["key"])
            else:
                text = "unknown tool"
            msgs.append({"role": "tool", "tool_call_id": c.get("id"), "content": text[:3000]})
    return "", outputs, via
