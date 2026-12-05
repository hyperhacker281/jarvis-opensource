"""Jarvis brain: login, /api/ask (text) and /api/listen (voice) -> offline skills; AI only after the owner says "granted"."""
import asyncio, hashlib, hmac, json, logging, os, random, re, secrets, time, traceback
import httpx
from fastapi import Depends, FastAPI, File, Form, HTTPException, Request, UploadFile
from fastapi.responses import FileResponse, JSONResponse
from fastapi.staticfiles import StaticFiles
from . import claude, devices, engine, intents, llm, phone, skills, find, extras, apps, jobs, ambient, phone_settings, mail
from .services import USER, PASSWORD, clipvault, encore, jellyfin
from fastapi.responses import Response, StreamingResponse

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(name)s %(message)s")
log = logging.getLogger("jarvis")
SECRET = os.environ.get("SESSION_SECRET", "").encode()
if not USER or not PASSWORD or len(SECRET) < 32:
    raise RuntimeError("Set OWNER_USER, OWNER_PASSWORD and SESSION_SECRET (32 or more characters)")
EARS = os.environ.get("EARS_URL", "http://ears:9000")
COOKIE = "jarvis_session"
app = FastAPI()


@app.on_event("startup")
async def start_background():
    """Song reminders + server watchdog (extras.background)."""
    app.state.bg = asyncio.create_task(extras.background())
    app.state.room_watch = asyncio.create_task(room_watch())


async def room_watch():
    """The phone pauses the room while the laptop records it at home. When the laptop stops checking in (sleep, left
    home), wake the phone at once ("ambient.beat") so it asks again and takes over, instead of waiting for its own timer,
    which can stall while the phone sleeps (2026-11-20: no room recording overnight)."""
    nudged = 0.0
    while True:
        await asyncio.sleep(30)
        try:
            ph, lp = ambient.STATE.get("phone") or {}, ambient.STATE.get("laptop") or {}
            ans = ph.get("answer")
            stale = time.time() - lp.get("at", 0) > ambient.TOGETHER_FRESH
            if ans and ans[0] is False and stale and time.time() - nudged > 300:
                did, _ = devices.find("phone", "ambient.beat")
                if did:
                    nudged = time.time()
                    log.info("room watch: laptop silent, waking the phone to take over the room")
                    asyncio.create_task(_quiet(devices.run(did, "ambient.beat", {}, timeout=15)))
        except Exception as e:
            log.warning("room watch: %s", e)


def with_voice(newp, old=None):
    """Remember who gave the command that a risky confirmation belongs to (voice ID)."""
    if old and old.get("voice") is not None:
        newp.update(voice=old["voice"], voice_secs=old.get("voice_secs"))
    else:
        v = extras.VOICE.get()
        if v:
            newp.update(voice=v["score"], voice_secs=v["secs"])
    return newp


def not_you():
    return dict(say="Sorry, sir, that didn't sound like your voice, so I won't do that. Ask me again yourself.", skill="voice_id")


@app.on_event("startup")
def warm():
    """Load the offline model into memory right away, so the first question isn't slow."""
    import threading

    def go():
        for _ in range(30):
            try:
                llm.chat(dict(kind="local", model=llm.LOCAL_MODEL), system_prompt(), [dict(role="user", content="hello")], timeout=180)
                log.info("offline model warm")
                return
            except Exception:
                time.sleep(20)
    # the local model is on the MacBook now: don't load it there every time the brain restarts
pending: dict = {}      # per session: {"kind": "confirm"|"ai", ...}
grants: dict = {}       # per session: AI allowed until (epoch)
YES = re.compile(r"^(yes|yeah|yep|yup|sure|ok|okay|confirm|confirmed|do it|go ahead|go|granted|permission granted|allowed|allow|you can|please do|affirmative)\b")
NO = re.compile(r"^(no|nope|cancel|stop|never ?mind|don't|do not|denied|not now|forget it)\b")


# ---------- login ----------
def sign(user):
    msg = f"{user}|{int(time.time())}"
    return msg + "|" + hmac.new(SECRET, msg.encode(), hashlib.sha256).hexdigest()


def current_user(request: Request):
    tok = request.cookies.get(COOKIE, "")
    try:
        user, ts, sig = tok.rsplit("|", 2)
        if hmac.compare_digest(hmac.new(SECRET, f"{user}|{ts}".encode(), hashlib.sha256).hexdigest(), sig) and time.time() - int(ts) < 180 * 86400:
            return tok[-16:]          # session key
    except ValueError:
        pass
    raise HTTPException(401, "Please log in")


@app.post("/api/login")
async def login(request: Request):
    b = await request.json()
    if not (hmac.compare_digest(str(b.get("user", "")).strip().lower(), USER.lower()) and hmac.compare_digest(str(b.get("password", "")), PASSWORD)):
        time.sleep(1)
        raise HTTPException(401, "Wrong username or password")
    r = JSONResponse({"ok": True})
    r.set_cookie(COOKIE, sign(USER), max_age=180 * 86400, httponly=True, secure=request.url.scheme == "https", samesite="lax")
    return r


@app.get("/api/me")
def me(sid=Depends(current_user)):
    return {"ok": True, "ai": claude.available()}


# ---------- thinking ----------
convo: dict = {}        # per session: recent turns [{role, content}] shared by every model, last list, last skill
prefs: dict = {}        # per session: preferred online provider id


def run_skill(sk, slots, text):
    try:
        out = sk["fn"](slots, engine.normalise(text))
    except httpx.HTTPError as e:
        log.warning("skill %s: %s", sk["name"], e)
        out = dict(say=f"I couldn't reach that service just now ({type(e).__name__}).")
    except Exception:
        log.error("skill %s failed\n%s", sk["name"], traceback.format_exc())
        out = dict(say="Something went wrong doing that.")
    out["skill"] = sk["name"]
    out["_slots"], out["_text"] = slots, text
    return out


def situation(sid):
    """What's going on right now, so models can answer 'who sings this', 'play more like it', 'what did you just show'."""
    c = skills.CLIENT.get() or {}
    h = history(sid)
    bits = [f"Now: {time.strftime('%A %H:%M')}.", f"The owner is talking on his {c.get('kind') or 'device'}."]
    city = (extras.kv_get("weather_city") or extras.kv_get("city") or {})
    if isinstance(city, dict) and city.get("name"):
        bits.append(f"He lives in {city['name']} (use it for local searches: events, tickets, shops, 'my city').")
    if c.get("song"):
        bits.append(f'Playing on this device: "{c["song"].get("title")}" by {c["song"].get("artist")} ({"playing" if c.get("playing") else "paused"}).')
    if h.get("items"):
        bits.append("Last list shown: " + "; ".join(f"{n + 1}. {t}" for n, t in enumerate(h["items"][:8])) + ".")
    if h.get("last"):
        bits.append(f'Last command: "{h["last"]["text"]}".')
    heard = ambient.recent(12)
    if heard:
        bits.append("\nHeard around the owner in the last minutes (his phone's listening memory: him, people near him, TV/videos; "
                    "fragmentary speech recognition, may have mistakes; newest line last). When he says 'this', 'that', 'this festival', "
                    "'this story', it means the NEWEST matching lines here, not something from earlier in the conversation. Use the exact "
                    "words heard for any web search. If it's unclear, say briefly what you heard and ask:\n" + heard)
    return "\nSituation: " + " ".join(bits)


def system_prompt():
    return ("You are JARVIS, the owner's personal assistant: calm, warm, witty, very brief, a touch of a British butler (always address him as sir). "
            "Answer directly: never open with an acknowledgement such as 'On it', 'Certainly', 'Right away' or 'Of course'; "
            "for a question like 'how are you' just answer it. "
            "You run privately on his own server and control his apps: music (Encore), videos (Reel), Clipvault (clipboard + password vault), his devices "
            "(phone, iPad, laptop) and the server.\n" + intents.GUIDE + "\nAnswer with JSON only.")


SESSION_GAP = 600          # a conversation ends after 10 minutes of quiet; the next wake starts a fresh one
OLD_CONVO = re.compile(r"\b(previous|earlier|last|old|past|yesterday'?s?) (conversation|chat|session|talk)s?\b|\bwhat did we (talk|discuss)|\bremember when\b")


def turns_for(sid, text=""):
    """The conversation the AI sees: this session's turns (all stored turns when he asks about a previous conversation)."""
    ts = history(sid)["turns"]
    if not OLD_CONVO.search(text or ""):
        cut, prev = len(ts), time.time()
        for i in range(len(ts) - 1, -1, -1):
            at = ts[i].get("at", 0)
            if prev - at > SESSION_GAP:
                break
            cut, prev = i, at
        ts = ts[cut:]
    return [dict(role=t["role"], content=t["content"]) for t in ts]


def history(sid):
    if sid not in convo:
        try:
            row = skills.db().execute("select v from kv where k = ?", (f"convo.{sid}",)).fetchone()
            convo[sid] = json.loads(row[0]) if row else dict(turns=[], items=[], last=None)
        except Exception:
            convo[sid] = dict(turns=[], items=[], last=None)
    return convo[sid]


def save_history(sid):
    with skills.db() as c:
        c.execute("insert or replace into kv (k, v) values (?, ?)", (f"convo.{sid}", json.dumps(convo.get(sid) or {})))


def note_turn(sid, text, out):
    h = history(sid)
    said = out.get("say", "")
    card = out.get("card") or {}
    if card.get("type") == "list" and card.get("items"):
        h["items"] = [i["title"] for i in card["items"]]
        said += " (Jarvis listed: " + "; ".join(f"{n + 1}. {t}" for n, t in enumerate(h["items"][:10])) + ")"
    if out.get("skill") and out.get("skill") not in ("cancel", "ai", "chat"):
        h["last"] = dict(skill=out["skill"], slots=out.get("_slots") or {}, text=out.get("_text") or text)
    now = time.time()
    if h["turns"] and now - h["turns"][-1].get("at", 0) > SESSION_GAP:   # a new conversation: forget the old list and command
        h["items"] = h["items"] if card.get("type") == "list" else []
        h["last"] = h["last"] if out.get("skill") else None
    if card.get("type") == "list":
        h["items_at"] = now
    h["turns"] = (h["turns"] + [dict(role="user", content=text, at=now), dict(role="assistant", content=said or "(done)", at=now)])[-60:]
    save_history(sid)


ORD = {"first": 1, "second": 2, "third": 3, "fourth": 4, "fifth": 5, "last": -1, "1st": 1, "2nd": 2, "3rd": 3}


INSTANT = re.compile(r"^(?:jarvis )?(?:pause|stop|stop it|stop the music|resume|continue|play|unpause|next|next song|skip|skip this|previous|previous song|go back|"
                     r"volume up|volume down|louder|quieter|turn it up|turn it down|mute|unmute|what time is it|time|what's the time|cancel|never mind|thanks?|thank you)[.!]?$")


# a bare acknowledgement in front of the real answer ("On it, sir. Playing X." / "Certainly! It's 5 pm.")
ACK = re.compile(r"^\s*(?:on it|certainly|right away|of course|sure(?: thing)?|absolutely|very well|understood|got it|okay|ok|alright|will do)"
                 r"(?:,?\s*sir)?\s*[.!,]+\s+(?!sir\b)(?=\S)", re.I)


def sirify(say):
    say = llm.spoken(say).strip()
    say = ACK.sub("", say, count=1)
    if say:
        say = say[0].upper() + say[1:]
    return _sirify(say)


def _sirify(say):
    """Jarvis always addresses the owner as sir: 'Paused.' -> 'Paused, sir.'; 'On it. Playing X.' -> 'On it, sir. Playing X.'"""
    if not say or re.search(r"\bsir\b", say, re.I):
        return say
    m = re.search(r"[.!?:](?=\s|$)", say)
    if not m:
        return say.rstrip() + ", sir."
    end = m.group(0) if m.group(0) != ":" else "."
    if m.group(0) == ":":
        return say[:m.start()] + ", sir:" + say[m.end():]
    return say[:m.start()] + ", sir" + end + say[m.end():]


def follow_up(sid, t):
    """Offline follow-ups: 'play the second one', 'play it', 'what about this month', 'and artists?'."""
    h = history(sid)
    # "one" / "van" / "2" / "the second" / "option 3" right after a list (speech often hears "one" as "van" or "won")
    WORDS = {"one": 1, "won": 1, "van": 1, "wan": 1, "1": 1, "two": 2, "2": 2, "three": 3, "tree": 3, "3": 3, "four": 4, "4": 4,
             "five": 5, "5": 5, "six": 6, "6": 6, "seven": 7, "7": 7, "eight": 8, "8": 8, "first": 1, "second": 2, "third": 3,
             "fourth": 4, "fifth": 5, "last": -1, "1st": 1, "2nd": 2, "3rd": 3}
    m = re.match(r"^(?:option |number |no |the |song |play (?:the |number |option )?)?(?P<w>[a-z0-9]+)(?: one| song| please| option)?(?: (?P=w))*[.!]?$", t)
    if m and h.get("items") and m.group("w") in WORDS and time.time() - h.get("items_at", 0) < SESSION_GAP:
        n = WORDS[m.group("w")]
        if abs(n) <= len(h["items"]):
            return f'play {h["items"][n - 1 if n > 0 else -1]}'
    m = re.match(r"^(?:play|open|start) (?:it|that|this|that one|this one|the (?P<o>\w+)(?: one| song| video)?|number (?P<n>\d+))$", t)
    if m and h["items"]:
        n = ORD.get(m.group("o") or "", None) if m.group("o") else int(m.group("n")) if m.group("n") else 1
        if n is None:
            return None
        title = h["items"][n - 1 if n > 0 else -1] if abs(n) <= len(h["items"]) else None
        if title:
            return f"play {title}"
    # "it is there" / "try again": run the last request again (the search is fuzzier now)
    if re.match(r"^(it is there|it's there|its there|it is in (my|the) (library|music)|try again|search again|look again|check again|you have it|i have it|again)$", t) and h["last"]:
        return h["last"]["text"]
    m = re.match(r"^(?:and |what about |how about |same for )(?P<w>.+)$", t)
    if m and h["last"]:
        w = m.group("w")
        if re.search(r"\b(today|week|month|year|all time|ever|overall)\b", w):
            base = re.sub(r"\b(today|this week|this month|this year|all time|of all time|ever|overall|last week|last month|last year)\b", "", h["last"]["text"]).strip()
            return f"{base} {w}"
        if re.search(r"\bartists?\b", w) and "song" in h["last"]["text"]:
            return h["last"]["text"].replace("songs", "artists").replace("song", "artist")
        if re.search(r"\bsongs?\b", w) and "artist" in h["last"]["text"]:
            return h["last"]["text"].replace("artists", "songs").replace("artist", "song")
    return None


def from_model(sid, sk_text, d, provider):
    """A model's answer -> run the command it chose, or speak its reply."""
    cmd = intents.to_command(d) or (d.get("command") or "").strip()
    if cmd:
        sk, slots, how = engine.match(cmd)
        if sk:
            log.info("model (%s) -> '%s' -> %s", provider, cmd, sk["name"])
            out = handle_skill(sid, sk, slots, cmd)
            out["via"] = provider
            return out
    if (d.get("reply") or "").strip():
        return dict(say=d["reply"].strip(), skill="chat", via=provider)
    return None


def ask_cloud(sid, text):
    msgs = turns_for(sid, text) + [dict(role="user", content=text)]
    d, provider = llm.ask_chain(system_prompt() + situation(sid), msgs, prefer=prefs.get(sid))
    out = from_model(sid, text, d, provider) or dict(say="I'm afraid I don't have an answer for that.", skill="chat", via=provider)
    out["ai"] = True
    return out


def handle_skill(sid, sk, slots, text):
    if sk["confirm"]:
        pending[sid] = with_voice(dict(kind="confirm", skill=sk["name"], slots=slots, text=text, at=time.time()))
        return dict(say=sk["confirm"](slots), confirm=True, skill=sk["name"])
    out = run_skill(sk, slots, text)
    if out.get("pending") and out["pending"].get("kind") == "enroll":
        pending[sid] = dict(out.pop("pending"), at=time.time())
    if out.get("ai_prefer"):
        prefs[sid] = out["ai_prefer"]
    return out


def think(sid, text):
    if _echo(text):
        log.info("ignored own voice: %r", text[:80])
        return dict(say="", skill="echo")
    t = engine.normalise(text)
    p = pending.pop(sid, None)
    if p and p["kind"] == "enroll":          # voice ID setup needs his recorded voice (handled in /api/listen)
        if NO.search(t):
            return dict(say="Voice ID setup cancelled.", skill="voice_enroll")
        if time.time() - p["at"] > 180:
            p = None                          # forgotten after 3 minutes
        elif extras.enroll_like(text, p["n"]) and p.get("asks", 0) >= 1:
            # the recording didn't reach me twice: never get stuck asking
            return dict(say="Sorry, sir, I still only got text, not a recording of your voice, so I've stopped the voice setup. "
                            "Update the Jarvis app from Clipvault and try again, or set it up with Hey Jarvis while the phone is locked.", skill="voice_enroll")
        elif extras.enroll_like(text, p["n"]):  # he said the line, but through on-device speech (text only): record it instead
            pending[sid] = dict(p, asks=p.get("asks", 0) + 1)
            return dict(say="I need a recording of your voice for this, sir. Once more, please. " + extras.ENROLL_LINES[p["n"]],
                        skill="voice_enroll", record=True)
        p = None                              # anything else: setup is dropped and the command runs normally
    if p and p["kind"] == "call_pick" and time.time() - p["at"] < 180:
        if NO.search(t) or re.search(r"\b(cancel|don'?t call|do not call|stop|never mind)\b", t):
            return dict(say="Okay, not calling.", skill="cancel")
        c = phone.wa_choose(t, p["cands"])
        if c:
            return dict(phone.call_now(c, p["dev"]), skill="call")
        pending[sid] = p
        return dict(say="Which one, sir? Say the number or the name.", skill="call")
    if p and p["kind"] in ("mail_pick", "mail_send") and time.time() - p["at"] < 300:
        if NO.search(t) or re.search(r"\b(cancel|don'?t send|do not send|stop)\b", t):
            return dict(say="Okay, not sending it.", skill="cancel")
        if p["kind"] == "mail_pick":
            c = mail.choose(t, p["cands"])
            if c:
                out = mail.confirm_out(c, p["msg"], p["acc"])
                pending[sid] = with_voice(dict(out.pop("pending"), at=time.time()), p)
                return dict(out, skill="mail_send")
            pending[sid] = p
            return dict(say="Which one, sir? Say the number or part of the address.", skill="mail_send", expect=True)
        if YES.search(t) or re.search(r"^(?:yes |yeah |ok |okay )?(?:send|send it|send that|send the email|send now)\b", t):
            if extras.voice_ok(p) is False:
                return not_you()
            try:
                mail.send(p["acc"], p["to"], p["subject"], p["body"])
                return dict(say=f"Sent to {p['name']}, sir.", skill="mail_send")
            except Exception as e:
                return dict(say=f"The email didn't send, sir: {e}", skill="mail_send")
        p = None                              # something else entirely: forget the draft
    if p and p["kind"] in ("wa_pick", "wa_send") and time.time() - p["at"] < 180:
        if NO.search(t) or re.search(r"\b(cancel|don'?t send|do not send|stop)\b", t):
            return dict(say="Okay, not sending it.", skill="cancel")
        if p["kind"] == "wa_pick":
            c = phone.wa_choose(t, p["cands"])
            if c:
                out = phone.wa_confirm(c, p["msg"], p["dev"])
                pending[sid] = with_voice(dict(out.pop("pending"), at=time.time()), p)
                return out
            pending[sid] = p                  # not understood: ask again
            return dict(say="Which one, sir? Say the number or the name.", skill="whatsapp_send")
        if YES.search(t) or re.search(r"^(?:yes |yeah |ok |okay )?(?:send|send it|send that|send the message|send now)\b", t):
            if extras.voice_ok(p) is False:
                return not_you()
            return dict(say="", native=dict(action="whatsapp.send", args=dict(to=p["name"], number=p["number"], text=p["msg"]), kind=p["dev"]),
                        after="wa_sent", ctx=dict(who=p["name"]), skill="whatsapp_send")
        p = None                              # something else entirely: forget the message
    if p and time.time() - p["at"] < 120:
        if YES.search(t):
            if p["kind"] == "confirm":
                if extras.risky(p) and extras.voice_ok(p) is False:
                    return not_you()
                sk = next(s for s in engine.SKILLS if s["name"] == p["skill"])
                return run_skill(sk, p["slots"], p["text"])
            if p["kind"] == "ai":
                m = re.search(r"(\d+|ten|five|thirty|fifteen|twenty) ?(min|minute|hour)", t)
                if m:
                    n = engine.number(m.group(1)) or 10
                    grants[sid] = time.time() + n * (3600 if m.group(2).startswith("hour") else 60)
                return ask_cloud(sid, p["text"])
        if NO.search(t):
            return dict(say=random.choice(["Very well.", "Okay, cancelled.", "No problem."]), skill="cancel")
    fu = follow_up(sid, t)
    # exact commands (briefing, reminders, memory, voice ID, time, volume...) run straight away: no AI round trip
    if not fu and not OLD_CONVO.search(t):
        sk0, sl0, how0 = engine.match(text)
        if sk0 and how0 == "pattern" and sk0["name"] in extras.EXACT:
            out = handle_skill(sid, sk0, sl0, text)
            if not out.get("miss"):
                log.info("'%s' -> %s (exact)", text, sk0["name"])
                return out
        if sk0 and how0 == "pattern" and sk0["name"] in extras.QUICK:
            # fast lane: plain requests (weather, notes, calls, messages, timers...) run the command at once and the
            # fast model only words the result; anything it can't do falls through to the full agent
            t0 = time.time()
            out = handle_skill(sid, sk0, sl0, text)
            if not out.get("miss"):
                if out.get("say") and not (out.get("native") or out.get("confirm") or out.get("player") or out.get("pending")):
                    said = llm.word(text, out["say"])
                    if said:
                        out["say"] = said
                log.info("'%s' -> %s (fast lane %.1fs)", text, sk0["name"], time.time() - t0)
                return out
    # AI first: the model reads the conversation and situation and calls the tools (Jarvis commands, web search).
    # Instant controls stay rule-based; the rules below are the backup when the free AI is unreachable.
    if not fu and llm.settings().get("ai_first", True) and not llm.settings().get("ask_first") and not INSTANT.match(t):
        try:
            out = run_agent(sid, text)
            if out and (out.get("say") or out.get("native") or out.get("player") or out.get("card")):
                return out
        except Exception as e:
            log.warning("agent first: %s", e)
    if fu:
        sk, slots, how = engine.match(fu)
        if sk:
            return handle_skill(sid, sk, slots, fu)
    # two requests in one sentence: "is clipvault running and is my phone connected to the laptop"
    parts = re.split(r"\s+(?:and|also|then)\s+(?=(?:is|are|what|how|which|who|play|send|set|show|list|tell|remind|did|do)\b)", t, maxsplit=1)
    if len(parts) == 2:
        a = engine.match(parts[0])
        fu2, r1 = None, None
        LISTS = ("find", "find_music", "top_songs", "top_artists", "most_skipped", "playlists", "playlist_songs", "videos", "videos_new", "discover", "last_clip", "notes")
        if a[0] and a[0]["name"] in LISTS:
            r1 = run_skill(a[0], a[1], parts[0])
            c1 = r1.get("card") or {}
            if c1.get("type") == "list" and c1.get("items"):       # "show my top songs and play the second one"
                history(sid)["items"] = [i["title"] for i in c1["items"]]
            fu2 = follow_up(sid, parts[1])
        b = engine.match(fu2 or parts[1])
        if a[0] and b[0] and (a[0]["name"] != b[0]["name"] or fu2) and not a[0]["confirm"] and not b[0]["confirm"]:
            r1 = r1 or run_skill(a[0], a[1], parts[0])
            r2 = run_skill(b[0], b[1], fu2 or parts[1])
            return dict(say=f'{r1.get("say", "")} {r2.get("say", "")}'.strip(), card=r2.get("card") or r1.get("card"), player=r2.get("player") or r1.get("player"),
                        cards=[c for c in (r1.get("card"), r2.get("card")) if c], skill=f'{a[0]["name"]}+{b[0]["name"]}')
    sk, slots, how = engine.match(text)
    first = None
    # "set a timer and tell me a joke": one half isn't a command -> let the AI do both (it can run the command as a tool)
    if sk and len(parts) == 2 and not (engine.match(parts[0])[0] and engine.match(parts[1])[0]) and not sk["confirm"]:
        try:
            out = run_agent(sid, text)
            if out:
                return out
        except Exception as e:
            log.warning("agent (mixed request): %s", e)
    if sk:
        log.info("'%s' -> %s (%s) %s", text, sk["name"], how, slots)
        first = handle_skill(sid, sk, slots, text)
        if not first.get("miss"):
            return first
    # AI: the free online models first (no permission needed), Claude only if switched on, the offline model as backup.
    # Every model gets the same conversation + situation, so switching model mid-conversation keeps the context.
    st = llm.settings()
    if st["ask_first"] and grants.get(sid, 0) < time.time() and any(p.get("cloud") for p in llm.chain()):
        try:   # offline first, then ask before going online
            d, provider = llm.ask_chain(system_prompt() + situation(sid), turns_for(sid, text) + [dict(role="user", content=text)], skip_online=True)
            if d.get("intent") != "cloud":
                out = from_model(sid, text, d, "offline")
                if out and not (first and out.get("miss")):
                    return out
        except Exception as e:
            log.warning("offline model: %s", e)
        pending[sid] = dict(kind="ai", text=text, at=time.time())
        return dict(say="That needs online AI. Shall I?", ai_offer=True, skill=None)
    # 1) the free online models with tools (FreeLLMAPI): fast chain for quick asks, smart chain for knowledge; sticky per conversation
    try:
        out = run_agent(sid, text)
        if out:
            return out
    except Exception as e:
        log.warning("agent: %s", e)
    # 2) Claude (if switched on) / other providers / the offline model, all with the same conversation
    try:
        d, provider = llm.ask_chain(system_prompt() + situation(sid), turns_for(sid, text) + [dict(role="user", content=text)], prefer=prefs.get(sid))
        log.info("%s %sms: %s", provider, d.get("_ms"), {k: d.get(k) for k in ("intent", "q", "reply")})
        if d.get("intent") == "cloud" and not d.get("_cloud"):
            return first or dict(say="I can't answer that offline, and no online AI is set up yet. Add keys in FreeLLMAPI.", skill=None)
        out = from_model(sid, text, d, provider if d.get("_cloud") else "offline")
        if out and not (first and out.get("miss")):
            return out
    except Exception as e:
        log.warning("AI chain: %s", e)
    return first or dict(say="I'm not sure how to help with that, sir.", skill=None)


def tool_command(sid, cmd):
    """The agent's run_command tool: a Jarvis command -> (text for the model, Jarvis output)."""
    sk, slots, how = engine.match(cmd)
    if not sk:
        return "Jarvis has no such command. Use a command from the list, or answer yourself.", None
    if sk["name"] in ("voice_enroll", "voice_off") or re.search(r"\bmy voice\b|\bvoice (id|print)", cmd.lower()):
        return ("Voice ID setup can only be started or removed by the owner saying it himself "
                "(“learn my voice” / “redo my voice ID” / “turn off voice ID”). Do not run it; just tell him that.", None)
    out = handle_skill(sid, sk, slots, cmd)
    if out.get("confirm"):
        return "This needs the owner's confirmation; Jarvis asked him. Tell him to say yes to confirm.", out
    if out.get("native"):
        return "Started on the device.", out
    bits = [out.get("say") or "done"]
    card = out.get("card") or {}
    if card.get("items"):
        bits.append("Shown: " + "; ".join(f'{n + 1}. {i["title"]}{" (" + i["sub"] + ")" if i.get("sub") else ""}' for n, i in enumerate(card["items"][:10])))
    if card.get("tiles"):
        bits.append("; ".join(f'{t["label"]}: {t["value"]}' for t in card["tiles"]))
    if card.get("rows"):
        bits.append("; ".join(f'{r["name"]}: {"ok" if r["ok"] else "not ok"} {r.get("sub", "")}' for r in card["rows"][:12]))
    return " ".join(bits), out


def agent_prompt():
    exact = {   # the formats the command parser understands best (times always with am/pm)
        "play": "play <song / artist / playlist / mood or genre like romantic, party, sad / 'something' for a random mix>[ on the phone/ipad/laptop]",
        "alarm": "set an alarm for <7:30 am>[ tomorrow / on monday]",
        "timer": "set a timer for <20> <minutes> [to <label>]",
        "reminder": "remind me in <20 minutes> to <text>   or   remind me to <text> at <5 pm>[ tomorrow]",
        "calendar": "what is on my calendar <today / tomorrow / this week / on friday>",
        "calendar_add": "add <title> on <friday / tomorrow / 14 march> at <3 pm> to my calendar",
        "find": "do i have <lecture / meeting / song / video / note name>[ today / tomorrow]   (searches calendar, music, videos, notes)",
    }
    cmds = "\n".join(f"- {exact.get(k) or t.format(period='this week', q='<name>', text='<text>', dev='phone', on_dev=' [on the phone/ipad/laptop]', n=5, unit='minutes')}"
                      for k, t in intents.TEMPLATES.items())
    return ("You are JARVIS, the owner's personal assistant: calm, warm, witty, very brief, a touch of a British butler (always address him as sir). "
            "You run privately on his own server and control his apps: music (Encore), videos (Reel), Clipvault (clipboard + vault), his "
            "phone, iPad and laptop, and the server. Remember everything said in this conversation.\n"
            "Commands run_command understands (fill in the <...>):\n" + cmds +
            "\n- good morning   (the daily briefing: weather, calendar, WhatsApp, reminders, music, server)"
            "\n- remind me to <text> when i get home   /   remind me to <text> when i leave work   /   remind me to <text> after this song"
            "\n- remember that <fact>   /   forget <fact>   /   any server alerts   /   is voice id on"
            "\n- read my whatsapp messages[ from <name>]\n- whatsapp <name> saying <text>   (use the owner's EXACT words for <text>; Jarvis finds the contact, asks which one if needed, confirms by voice, then sends)"
            "\n- create a resume for this job   (Jarvis reads the job ad open on his phone screen, finds the full job description, and his resume app makes "
            "a tailored resume + cover letter in the background; the Resume Matcher dashboard shows the result. Use it for ANY wish to make a resume, CV, cover letter or application "
            "for the job/page/ad he is looking at, even when worded loosely or misheard, e.g. 'creator azuma for this job')"
            "\n- show the bubble   /   hide the bubble   (the floating Jarvis orb on his phone screen)"
            "\n- what did <my friend / we / they> talk about <yesterday / 2 days ago / this morning / today>   (listening memory: what his phone heard "
            "around him, up to 7 days of transcripts plus older daily summaries)   /   pause listening memory   /   resume listening memory"
            "\n- any new emails   /   read my emails from <name>   /   find emails <from/about> <x>"
            "\n- send an email to <name>[ from <a workplace or organization>] saying <his exact words>[ from my work email]   "
            "(Jarvis finds the address in his mail, asks which one if several, reads the draft back and sends only after yes)"
            "\n- turn <on/off> <wifi / bluetooth / mobile data / airplane mode / battery saver / do not disturb / location / auto rotate / nfc>   /   brightness <40> percent   (phone settings)"
            "\n- open <url> on my <phone / laptop / ipad>   (after web_search, to open a page such as a ticket site he asked for)"
            "\n- any new threats in mayorshield[ today / this week]   (open flags, threats and harassment in his MayorShield app)"
            "\n- which jobs did i apply to[ today / this week / this month]   /   did i apply to <company>   (his job application tracker)")


def run_agent(sid, text):
    if not any(p["id"] == "freellm" and p.get("key") and p.get("enabled") for p in llm.load()):
        return None
    profile = llm.profile_for(text)
    t0 = time.time()
    reply, outs, via = llm.agent(agent_prompt() + extras.memory_prompt() + situation(sid), turns_for(sid, text) + [dict(role="user", content=text)],
                                 lambda c: tool_command(sid, c), session=f"jarvis-{sid}", profile=profile)
    log.info("agent %s via %s %.1fs: %r tools=%s", profile, via, time.time() - t0, reply[:80], [o.get("skill") for o in outs])
    if not reply and not outs:
        return None
    # it claims to have done something without running a command: don't trust it, let the command rules do it
    if not outs and engine.match(engine.normalise(text))[0] and re.search(
            r"\b(i'll|i will|i've|i have|done|set|added|playing|started|calling|sent|reminding|scheduled|booked|on it)\b", reply.lower()):
        log.info("agent claimed an action without a tool: using the command rules")
        return None
    for o in outs:
        if o.get("native") or o.get("confirm"):
            return dict(o, via=via)
    out = dict(say=reply or (outs[-1].get("say") if outs else ""), skill="agent", via=via)
    cards = [o["card"] for o in outs if o.get("card")]
    if cards:
        out["card"], out["cards"] = cards[-1], cards
    players = [o["player"] for o in outs if o.get("player")]
    if players:
        out["player"] = players[-1]
    if outs:
        out["_slots"], out["_text"] = outs[-1].get("_slots"), outs[-1].get("_text")
        out["skill"] = outs[-1].get("skill")
    return out


native_wait: dict = {}   # rid -> (sid, formatter, ctx, said_so_far, heard)
native_voice: dict = {}  # rid -> voice ID check of the command that started it
NAMES = {"phone": "phone", "ipad": "iPad", "laptop": "laptop"}


async def resolve(sid, out, heard=""):
    if out.pop("brief", None):
        out = dict(out, **await extras.build_briefing())
    out = await _resolve(sid, out, heard)
    if out.get("pending"):           # an after-handler asked something (which contact? send it?): remember it for the answer
        pending[sid] = with_voice(dict(out.pop("pending"), at=time.time()))
    return out


SPOKEN: list = []   # (time, text) Jarvis said in the last 2 minutes: a mic hearing it back is not a command


def _echo(text):
    """2026-11-22: the laptop heard Jarvis' own "I'm finding the full job description..." and ran the job again, ten times."""
    now = time.time()
    SPOKEN[:] = [x for x in SPOKEN if now - x[0] < 120]
    return bool(SPOKEN) and ambient._is_own(text, [x[1] for x in SPOKEN])


def ready(out):
    """Sentence pieces for the voice, and the first ones made already (the device asks for them a moment later)."""
    say = out.get("say") or ""
    if say:
        SPOKEN.append((time.time(), say.lower()))
        out["chunks"] = extras.chunks(say)
        asyncio.get_event_loop().create_task(extras.prewarm(EARS, out["chunks"]))
    return out


async def _quiet(coro):
    try:
        await coro
    except Exception:
        pass


async def _resolve(sid, out, heard=""):
    """Run device actions a skill asked for: on this device through the page, or on another connected Jarvis app."""
    for _ in range(4):
        n = out.pop("native", None)
        if not n:
            return out
        fmt, ctx = out.pop("after", "ok"), out.pop("ctx", {})
        kind = n.get("kind")
        if kind is None:   # the device you're talking on: the page runs it and calls /api/native/done
            rid = secrets.token_hex(6)
            native_wait[rid] = (sid, fmt, ctx, out.get("say", ""), heard)
            native_voice[rid] = extras.VOICE.get()      # the result comes in a new request: keep who gave the command
            out["native"] = dict(rid=rid, action=n["action"], args=n["args"])
            return out
        for extra in n.get("also") or ():   # same action on other devices too, best effort (e.g. listening memory on the laptop)
            xid, _ = devices.find(extra, n["action"])
            if xid:
                asyncio.create_task(_quiet(devices.run(xid, n["action"], n["args"])))
        did, dev = devices.find(None if kind == "any" else kind, n["action"])
        if not did:
            where = f"your {NAMES.get(kind, kind)}" if kind != "any" else "any of your devices"
            app = "the Jarvis app" if kind != "ipad" else "DevCon's Jarvis tab"
            return dict(out, say=f"I can't do that: {app} isn't connected on {where}.")
        try:
            r = await devices.run(did, n["action"], n["args"])
        except (asyncio.TimeoutError, RuntimeError):
            r = dict(ok=False, error="timeout")
        nxt = phone.AFTER.get(fmt, phone.AFTER["ok"])(r, ctx)
        say = " ".join(x for x in (out.get("say", ""), nxt.get("say", "")) if x)
        out = dict(out, **{k: v for k, v in nxt.items() if k != "say"}, say=say)
    return out


@app.post("/api/native/done")
async def native_done(request: Request, sid=Depends(current_user)):
    b = await request.json()
    w = native_wait.pop(str(b.get("rid")), None)
    if not w:
        return dict(say="")
    _, fmt, ctx, said, heard = w
    extras.VOICE.set(native_voice.pop(str(b.get("rid")), None))
    r = dict(ok=bool(b.get("ok")), data=b.get("data"), error=b.get("error"))
    nxt = phone.AFTER.get(fmt, phone.AFTER["ok"])(r, ctx)
    out = await resolve(sid, nxt, heard)
    out["say"] = sirify(out.get("say"))
    note_turn(sid, heard or "(device action)", out)
    return ready(out)


# ---------------- device link (Android service, Windows tray) ----------------
@app.get("/api/device/events")
async def device_events(id: str, kind: str = "phone", name: str = "", caps: str = "", sid=Depends(current_user)):
    return StreamingResponse(devices.stream(id[:60], kind if kind in NAMES else "phone", name, caps), media_type="text/event-stream",
                             headers={"Cache-Control": "no-store", "X-Accel-Buffering": "no"})


@app.post("/api/device/result")
async def device_result(request: Request, sid=Depends(current_user)):
    b = await request.json()
    devices.result(str(b.get("rid")), bool(b.get("ok")), b.get("data"), b.get("error"))
    return {"ok": True}


@app.post("/api/devices/run")
async def devices_run(request: Request, sid=Depends(current_user)):
    """Owner tool: run one action on a connected device (e.g. wake.status for diagnostics)."""
    b = await request.json()
    # a device id picks that app; otherwise the first app of that kind that can do the action (2026-11-21: without a kind,
    # meetingtranslate.set went to the phone first and came back "unsupported action")
    want = b.get("device") or b.get("id")
    if want:
        dev = want if want in devices.devices else None
    else:
        dev, _ = devices.find(kind=b.get("kind") or None, action=b.get("action"))
    if not dev:
        return {"ok": False, "error": "no such device connected"}
    try:
        return {"ok": True, "data": await devices.run(dev, b["action"], b.get("args") or {}, timeout=min(120, float(b.get("timeout") or 15)))}
    except Exception as e:
        return {"ok": False, "error": str(e)}


@app.get("/api/devices")
def devices_list(sid=Depends(current_user)):
    return devices.public()


def remember_turn(sid, text, out):
    # waiting for a device result: /api/native/done records this turn with the real answer (no "(done)" duplicates)
    if not (isinstance(out.get("native"), dict) and out["native"].get("rid")):
        note_turn(sid, text, out)
    for k in ("_slots", "_text", "ai_prefer"):
        out.pop(k, None)
    with skills.db() as c:
        c.execute("insert into history (said, skill, reply, at) values (?, ?, ?, ?)", (text, out.get("skill"), out.get("say", ""), time.time()))


@app.post("/api/ask")
async def ask(request: Request, sid=Depends(current_user)):
    b = await request.json()
    text = str(b.get("text", "")).strip()[:500]
    if not text:
        return dict(say="")
    skills.CLIENT.set(b.get("client") or {})
    out = await resolve(sid, await asyncio.to_thread(safe_think, sid, text), text)
    out["say"] = sirify(out.get("say"))
    out["heard"] = text
    remember_turn(sid, text, out)
    return ready(out)


def safe_think(sid, text):
    try:
        return think(sid, text)
    except Exception as e:
        log.error("think failed\n%s", traceback.format_exc())
        return dict(say="The AI didn't answer: " + str(e)[:140], skill="ai")


# ---------- voice ----------
_vocab = {"t": 0, "words": ""}


def vocab():
    """Names Whisper should expect: projects, devices, top artists, playlists, mixes."""
    if time.time() - _vocab["t"] < 3600:
        return _vocab["words"]
    words = ["Jarvis", "Encore", "Reel", "Clipvault", "DevCon", "Jellyfin", "Coolify", "n8n", "Jupyter", "iPad", "WARP", "AI DJ", "Google Drive", "resume", "cover letter", "MayorShield", "bubble", "job",
             "what did you hear", "listening memory", "Wi-Fi", "Bluetooth", "email"]
    try:
        st = encore.get("/api/stats", range="365d")
        words += [a["name"] for a in st.get("top_artists", [])[:25]]
        words += [p["name"] for p in encore.sub("getPlaylists").get("playlists", {}).get("playlist", [])][:20]
        words = [w for w in (re.sub(r"[^\w\s&'.,-]", "", x).strip() for x in words) if w]   # no emoji: Whisper echoes them
    except Exception:
        pass
    _vocab.update(t=time.time(), words=", ".join(dict.fromkeys(words)))
    return _vocab["words"]


# ---------- one answer when several devices hear "Jarvis" (owner, 2026-11-17: phone and laptop both answered) ----------
SAID_JARVIS = re.compile(r"(?i)\b(hey|hi|ok|okay)?\W*(j|ch|dj|g|tr)(a|e|aa|er|ar)r?(v|b|w)(i|ee|e|a)s\b|jarvis")
WAKE_PRIORITY = {"phone": 0, "ipad": 1, "laptop": 2}
_wakes: list = []


def wake_kind(request):
    c = skills.CLIENT.get() or {}
    if c.get("kind"):
        return c["kind"]
    ua = request.headers.get("user-agent", "").lower()
    return "phone" if "android" in ua else "ipad" if ("ipad" in ua or "ios" in ua) else "laptop" if "windows" in ua else "other"


async def wake_arbiter(kind, run):
    """Each device checks its own "Jarvis" here. Checks arriving within 2 s of each other are the same call: once all of
    them are transcribed, only the best device (phone > iPad > laptop > other, then the earliest) keeps its wake; the
    others get an empty text, so they stay quiet. A lone device isn't delayed."""
    me = dict(t=time.time(), kind=kind, ok=None)
    _wakes[:] = [w for w in _wakes if me["t"] - w["t"] < 15]
    _wakes.append(me)
    res = await run()
    me["ok"] = bool(SAID_JARVIS.search(res.get("text") or ""))
    if not me["ok"]:
        return res
    same = lambda: [w for w in _wakes if abs(w["t"] - me["t"]) <= 2.0]
    end = time.time() + 3.0
    while time.time() < end and any(w["ok"] is None for w in same()):
        await asyncio.sleep(0.08)
    if len(same()) > 1:
        await asyncio.sleep(0.15)          # a second device whose check started just after ours
    best = min((w for w in same() if w["ok"]), key=lambda w: (WAKE_PRIORITY.get(w["kind"], 3), w["t"]))
    if best is me:
        return res
    log.info("wake on %s yielded to %s", kind, best["kind"])
    return dict(res, text="", yielded=best["kind"])


@app.post("/api/listen")
async def listen(request: Request, audio: UploadFile = File(...), mode: str = Form("main"), client: str = Form("{}"), sid=Depends(current_user)):
    data = await audio.read()
    try:
        skills.CLIENT.set(json.loads(client))
    except ValueError:
        pass

    async def stt(m, prompt=None):
        if prompt is None:
            prompt = await asyncio.to_thread(vocab)
        async with httpx.AsyncClient(timeout=90) as c:
            r = await c.post(f"{EARS}/transcribe", files={"audio": (audio.filename or "a.webm", data, audio.content_type or "audio/webm")},
                             data={"prompt": prompt, "mode": m})
        return r.json()

    # wake check: NO hints (song names made Whisper echo "🆕 Discover Weekly" back on short clips); live captions: plain hints
    if mode == "wake":
        # measured: base.en + this hint hears "Jarvis" right in ~1.5 s; small.en without it heard "JAVAS"
        return await wake_arbiter(wake_kind(request), lambda: stt("fast", "Hey Jarvis."))
    if mode == "live":
        return await stt("fast", "Jarvis")
    p = pending.get(sid)
    enrolling = bool(p and p["kind"] == "enroll")
    vp = asyncio.create_task(voiceprint(data, audio.filename, audio.content_type)) if mode == "main" and (enrolling or extras.enrolled()) else None
    d = await stt(mode)
    if mode == "fast":
        return d
    if vp:
        v = await vp
        if enrolling and (d.get("text") or "").strip():
            if NO.search(engine.normalise(d["text"])):
                pending.pop(sid, None)
                out = dict(say="Voice ID setup cancelled, sir.", heard=d["text"], skill="voice_enroll")
                remember_turn(sid, d["text"], out)
                return ready(out)
            if extras.enroll_like(d["text"], p["n"]):
                out = dict(enroll_step(sid, p, v), heard=d["text"])
                remember_turn(sid, d["text"] + " (voice ID setup sentence)", out)
                return ready(out)
            pending.pop(sid, None)            # a different command: stop the setup and do what he asked
        if v and extras.enrolled():
            sc = extras.score(v["emb"])
            extras.VOICE.set(dict(score=sc, secs=v["secs"]))
            extras.kv_set("voice_last", dict(score=round(sc, 3), at=time.time()))
    text = re.sub(r"^\W*(?:(?:hey|ok|okay|hi)\W+)?(?:jarvis|jervis|travis)\b\W*", "", d.get("text", "").strip(), flags=re.I)
    if not text or re.fullmatch(r"[\s.!?,]*|(thank you|thanks for watching|you)[.!]?", text.lower()):
        return dict(heard="", say="", stt=d)
    had_pending = sid in pending
    out = await asyncio.to_thread(safe_think, sid, text)   # the AI can take seconds: never block other requests
    # still not understood: listen again with the big, slower model, then think once more
    if mode == "main" and out.get("ai_offer") and not had_pending:
        d2 = await stt("careful")
        t2 = (d2.get("text") or "").strip()
        if t2 and t2.lower() != text.lower():
            pending.pop(sid, None)
            out2 = await asyncio.to_thread(safe_think, sid, t2)
            if not out2.get("ai_offer"):
                d, text, out = d2, t2, out2
    out = await resolve(sid, out, text)
    out.update(heard=text, stt=dict(seconds=d.get("seconds")), say=sirify(out.get("say")))
    remember_turn(sid, text, out)
    return ready(out)


async def voiceprint(data, name, ctype):
    try:
        async with httpx.AsyncClient(timeout=20) as c:
            r = await c.post(f"{EARS}/voiceprint", files={"audio": (name or "a.webm", data, ctype or "audio/webm")})
        j = r.json()
        return j if j.get("emb") else None
    except Exception as e:
        log.info("voiceprint: %s", e)
        return None


def enroll_step(sid, p, v):
    if not v or v["secs"] < 1.5:
        return dict(say="That was a bit short, sir. Once more, please: " + extras.ENROLL_LINES[p["n"]], skill="voice_enroll", record=True)
    samples = p.get("samples", []) + [(v["emb"], v["secs"])]   # kept here until the last sentence: the old voiceprint stays meanwhile
    n = p["n"] + 1
    if n < len(extras.ENROLL_LINES):
        pending[sid] = dict(kind="enroll", n=n, samples=samples, at=time.time())
        return dict(say="Got it. " + extras.ENROLL_LINES[n], skill="voice_enroll", record=True)
    pending.pop(sid, None)
    extras.finish_enrollment(samples)
    return dict(say="Voice ID is on, sir. From now on WhatsApp messages, texts and app restarts need your voice.", skill="voice_enroll")


@app.post("/api/translate")
async def translate(request: Request, sid=Depends(current_user)):
    """Call translate on the phone: a finished sentence -> better translation than the phone's offline draft."""
    b = await request.json()
    t0 = time.time()
    out = await asyncio.to_thread(llm.translate, str(b.get("text", "")), str(b.get("from", "de")), str(b.get("to", "en")),
                                  [str(c) for c in (b.get("context") or [])][:3])
    return {"text": out, "ms": int((time.time() - t0) * 1000)}


# Whisper's favourite inventions on silence / music (subtitle credits it was trained on)
JUNK_STT = re.compile(r"untertitel|amara\.org|copyright|zdf|swr \d|fürs zuschauen|thanks? (you )?for watching|sous-titr|sottotitoli", re.I)


@app.post("/api/meeting/caption")
async def meeting_caption(request: Request, audio: UploadFile = File(...), src: str = Form("de", alias="from"), dst: str = Form("en", alias="to"),
                          context: str = Form("[]"), draft: str = Form("0"), quality: str = Form("final"), sid=Depends(current_user)):
    """Meeting translate on the laptop: one chunk of what the OTHER people said (16 kHz WAV of the call app's own sound)
    -> {text, translation, ms}. quality=partial: the phrase so far while they still talk (base model, no VAD filter, no
    prompt; ~1 s), quality=draft: only the quick pass (client is behind), final: small model (+3.5 s for 6-8 s of speech;
    measured 2026-11-21, German). draft=1 (old clients) streams NDJSON: quick draft, then the final line."""
    data = await audio.read()
    t0 = time.time()
    src2, dst2 = (src or "de").lower()[:2], (dst or "en").lower()[:2]
    try:
        ctx = [str(c)[:300] for c in json.loads(context or "[]")][-3:]
    except ValueError:
        ctx = []
    partial = quality == "partial"

    async def stt(mode):
        c = MEET_HTTP.get("c")
        if c is None:
            c = MEET_HTTP["c"] = httpx.AsyncClient(timeout=60)
        r = await c.post(f"{EARS}/transcribe", files={"audio": ("chunk.wav", data, "audio/wav")},
                         data={"mode": mode, "language": src2 if src2 != "au" else "auto", "vad": "0" if partial else "1",
                               "prompt": "" if partial else " ".join(ctx[-1:])})
        return r.json()

    async def one(mode, stage):
        try:
            d = await stt(mode)
        except Exception as e:
            log.info("meeting caption stt: %s", e)
            return dict(stage=stage, text="", translation="", error="speech server unreachable", ms=int((time.time() - t0) * 1000))
        text = ambient._unloop((d.get("text") or "").strip())
        if JUNK_STT.search(text) or re.fullmatch(r"[\W\d]*", text):
            text = ""
        lang = (d.get("language") or src2)[:2]
        # owner 2026-11-21: only German / English / Hindi — a 4th detected language is treated as the chosen source, never translated from
        if lang not in ("de", "en", "hi"):
            lang = src2 if src2 in ("de", "en", "hi") else "de"
        tr = ""
        t1 = time.time()
        if text:
            tr = text if lang == dst2 else (await asyncio.to_thread(llm.translate, text, lang, dst2, [] if partial else ctx, 1.5 if partial else 3.0) or "")
            tr = ambient._unloop(tr)
        if time.time() - t0 > (2.0 if partial else 6.0):
            log.info("meeting caption %s slow: %d ms (stt %d ms in ears, stt call %d ms, translate %d ms, %d KB audio)", stage, (time.time() - t0) * 1000,
                     (d.get("seconds") or 0) * 1000, (t1 - t0) * 1000, (time.time() - t1) * 1000, len(data) // 1024)
        return dict(stage=stage, text=text, translation=tr, lang=lang, stt_ms=int((d.get("seconds") or 0) * 1000),
                    ms=int((time.time() - t0) * 1000), error=d.get("error"))

    if partial:
        return await one("fast", "partial")
    if quality == "draft":
        return await one("fast", "final")
    if draft not in ("1", "true"):
        return await one("main", "final")

    async def stream():
        # one after the other: run in parallel on the VM's 4 cores the draft came ~1 s later and the final no sooner
        d = await one("fast", "draft")
        yield json.dumps(d) + "\n"
        yield json.dumps(await one("main", "final")) + "\n"
    return StreamingResponse(stream(), media_type="application/x-ndjson", headers={"Cache-Control": "no-store", "X-Accel-Buffering": "no"})


MEET_HTTP = {}   # one keep-alive client to ears for meeting captions (no new connection per partial)


@app.post("/api/meeting/translate")
async def meeting_translate(request: Request, sid=Depends(current_user)):
    """Meeting translate: text only (the laptop transcribed a partial itself and couldn't reach Google directly)."""
    b = await request.json()
    text = ambient._unloop(str(b.get("text", "")).strip()[:600])
    src2, dst2 = str(b.get("from") or "auto").lower()[:2], str(b.get("to") or "en").lower()[:2]
    t0 = time.time()
    tr = await asyncio.to_thread(llm.translate, text, "auto" if src2 == "au" else src2, dst2, [], 2.0) if text else ""
    return {"translation": tr or "", "ms": int((time.time() - t0) * 1000)}


@app.post("/api/ambient")
async def ambient_add(request: Request, sid=Depends(current_user)):
    """Listening memory: the phone posts what it transcribed around the owner (text only)."""
    b = await request.json()
    dev = b.get("device") or "phone"
    net = b.get("net") if isinstance(b.get("net"), dict) else None
    room, why = await asyncio.to_thread(ambient.room_for, dev, net, b.get("roomOn"), b.get("on"))
    n = await asyncio.to_thread(ambient.add, dev, b.get("items") or [], not room)
    return {"ok": True, "stored": n, "room": room, "why": why}


@app.get("/api/ambient/devices")
async def ambient_devices(sid=Depends(current_user)):
    """Listening memory: last heartbeat of each device and whether the laptop should record the room (debug)."""
    return {"state": ambient.STATE, "phoneRoom": ambient.phone_room()}


@app.post("/api/call/suggest")
async def call_suggest(request: Request, sid=Depends(current_user)):
    """Call translate: 2 replies the owner could say next (other person's language + meaning)."""
    b = await request.json()
    t0 = time.time()
    ctx = [dict(src=str(c.get("src", ""))[:400], dst=str(c.get("dst", ""))[:400]) for c in (b.get("context") or [])][-8:]
    if b.get("stream"):
        # laptop meeting assistant: NDJSON, one line per reply the moment it's complete, then {"done":...}
        import queue as _q, threading as _th
        q = _q.Queue()

        def work():
            try:
                for e in llm.suggest_stream(ctx, str(b.get("from", "de")), str(b.get("to", "en")), str(b.get("notes") or "")[:2000], 6.0):
                    q.put(e)
            except Exception as e:
                q.put({"done": True, "error": str(e)[:200]})
            q.put(None)
        _th.Thread(target=work, daemon=True).start()

        async def gen():
            while True:
                e = await asyncio.to_thread(q.get)
                if e is None:
                    return
                yield json.dumps(e, ensure_ascii=False) + "\n"
        return StreamingResponse(gen(), media_type="application/x-ndjson", headers={"Cache-Control": "no-store", "X-Accel-Buffering": "no"})
    out = await asyncio.to_thread(llm.call_suggest, ctx, str(b.get("from", "de")), str(b.get("to", "en")), 6.0, str(b.get("notes") or "")[:2000])
    return {"replies": out, "ms": int((time.time() - t0) * 1000)}


@app.get("/api/call/suggest/warm")
async def call_suggest_warm(sid=Depends(current_user)):
    """Meeting start: warm the keep-alive connection to the free models; returns the per-model speed table."""
    return {"models": await asyncio.to_thread(llm.suggest_warm)}


@app.post("/api/meeting/chat")
async def meeting_chat(request: Request, sid=Depends(current_user)):
    """Meeting assistant (laptop chat panel when Claude there can't be used; phone panel always):
    {question, notes, captions[], history[[q,a]], images[base64 JPEG], screen: ""|"screen"|"crop"} -> {answer, engine, ms}."""
    b = await request.json()
    t0 = time.time()
    hist = [(h[0], h[1]) for h in (b.get("history") or []) if isinstance(h, list) and len(h) == 2]
    # phone meeting assistant: screenshots (Read screen / crop) as base64 JPEG, at most 4 of ~3 MB
    imgs = [str(i) for i in (b.get("images") or []) if isinstance(i, str) and 100 < len(i) < 4_000_000][:4]
    out, model = await asyncio.to_thread(llm.meeting_chat, str(b.get("question", "")), str(b.get("notes") or ""),
                                         [str(c) for c in (b.get("captions") or [])], hist, 20.0, imgs, str(b.get("screen") or ""), True)
    return {"answer": out or "", "engine": model or "", "ms": int((time.time() - t0) * 1000)}


# ---------------- tailored resume for a job ad (Android share sheet / bubble, Windows hotkey / tray, voice) ----------------
@app.post("/api/resume/job")
async def resume_job(request: Request, sid=Depends(current_user)):
    """{url?, text?, title?, selected?, visible?, image? (base64 JPEG/PNG screenshot), app?, device?, dry?} -> the job
    (runs in the background; poll GET /api/resume/job/<id>). The same job within an hour returns the existing one."""
    b = await request.json()
    d = {k: b.get(k) for k in ("url", "text", "title", "selected", "visible", "image", "app", "device", "dry") if b.get(k)}
    for k in ("url", "title", "app", "device"):
        if k in d:
            d[k] = str(d[k])[:2000]
    for k in ("text", "selected", "visible"):
        if k in d:
            d[k] = str(d[k])[:60000]
    if "image" in d and not (isinstance(d["image"], str) and 100 < len(d["image"]) < 8_000_000):
        d.pop("image")
    if not any(d.get(k) for k in ("url", "text", "selected", "image")):
        raise HTTPException(400, "send a job link, its text or a screenshot")
    job, old = jobs.start(d, source="api")
    return dict(jobs.public(job), existing=old)


@app.get("/api/resume/job/{jid}")
def resume_job_status(jid: str, sid=Depends(current_user)):
    j = jobs.get(jid, poll=True)
    if not j:
        raise HTTPException(404, "no such job (the brain restarted?)")
    return jobs.public(j)


@app.get("/api/resume/job/{jid}/pdf")
async def resume_job_pdf(jid: str, doc: str = "resume", sid=Depends(current_user)):
    j = jobs.get(jid)
    if not j or not j.get("resume_id"):
        raise HTTPException(404, "no resume for that job yet")
    try:
        data, name = await jobs.pdf(j, "cover" if doc == "cover" else "resume")
    except httpx.HTTPError as e:
        raise HTTPException(502, f"the resume app couldn't make the PDF ({type(e).__name__})")
    return Response(data, media_type="application/pdf", headers={"Content-Disposition": f'attachment; filename="{name}"'})


@app.get("/api/resume/jobs")
def resume_jobs(sid=Depends(current_user)):
    return [jobs.public(j) for j in sorted(jobs.JOBS.values(), key=lambda j: -j["started"])[:20]]


@app.post("/api/device/place")
async def device_place(request: Request, sid=Depends(current_user)):
    """The phone joined or left a place's Wi-Fi (home, work...): place reminders fire."""
    b = await request.json()
    n = await extras.place_event(str(b.get("place", ""))[:40], "leave" if b.get("event") == "leave" else "arrive")
    return {"ok": True, "reminders": n}


@app.get("/api/ears")
async def ears_status(sid=Depends(current_user)):
    try:
        async with httpx.AsyncClient(timeout=5) as c:
            return (await c.get(f"{EARS}/healthz")).json()
    except Exception:
        return {"ok": False, "ready": False}


# ---------- voice out ----------
@app.post("/api/speak")
async def speak(request: Request, sid=Depends(current_user)):
    b = await request.json()
    async with httpx.AsyncClient(timeout=60) as c:
        r = await c.post(f"{EARS}/speak", data={"text": llm.spoken(str(b.get("text", "")))[:600], "voice": b.get("voice", "george"), "speed": str(b.get("speed", 1.0))})
    if r.status_code != 200:
        raise HTTPException(502, "voice unavailable")
    return Response(r.content, media_type="audio/mpeg", headers={"Cache-Control": "no-store"})


# ---------- music for Jarvis' own player (streams come from Encore inside the server) ----------
@app.get("/api/stream/{song_id}")
async def stream(song_id: str, request: Request, br: int = 0, sid=Depends(current_user)):
    c = httpx.AsyncClient(timeout=httpx.Timeout(60, connect=5))
    encore._login() if not encore.c.cookies else None
    hdr = {"Range": request.headers["range"]} if "range" in request.headers else {}
    req = c.build_request("GET", f"{encore.base}/api/stream/{song_id}", params={"br": br} if br else None, headers=hdr, cookies=dict(encore.c.cookies))
    r = await c.send(req, stream=True)
    if r.status_code == 401:
        await r.aclose()
        encore._login()
        req = c.build_request("GET", f"{encore.base}/api/stream/{song_id}", params={"br": br} if br else None, headers=hdr, cookies=dict(encore.c.cookies))
        r = await c.send(req, stream=True)
    keep = {k: v for k, v in r.headers.items() if k.lower() in ("content-type", "content-length", "content-range", "accept-ranges")}

    async def body():
        try:
            async for chunk in r.aiter_bytes(65536):
                yield chunk
        finally:
            await r.aclose()
            await c.aclose()
    return StreamingResponse(body(), status_code=r.status_code, headers=keep)


@app.get("/api/cover/{item_id}")
def cover(item_id: str, sid=Depends(current_user)):
    encore._login() if not encore.c.cookies else None
    r = encore.c.get(f"/api/cover/{item_id}", params={"size": 300})
    if r.status_code == 401:
        encore._login()
        r = encore.c.get(f"/api/cover/{item_id}", params={"size": 300})
    return Response(r.content, media_type=r.headers.get("content-type", "image/jpeg"), headers={"Cache-Control": "max-age=86400"})


# ---------- AI providers (settings) ----------
@app.get("/api/providers")
def providers(sid=Depends(current_user)):
    return dict(providers=llm.public(), presets=list(llm.PRESETS), prefer=prefs.get(sid))


@app.post("/api/providers")
async def provider_save(request: Request, sid=Depends(current_user)):
    return {"id": llm.upsert(await request.json())}


@app.delete("/api/providers/{pid}")
def provider_delete(pid: str, sid=Depends(current_user)):
    llm.remove(pid)
    return {"ok": True}


@app.get("/api/providers/{pid}/models")
def provider_models(pid: str, sid=Depends(current_user)):
    try:
        return {"models": llm.models(pid)}
    except Exception as e:
        raise HTTPException(400, f"Couldn't list models: {e}")


@app.post("/api/providers/{pid}/test")
def provider_test(pid: str, sid=Depends(current_user)):
    p = next((x for x in llm.load() if x["id"] == pid), None)
    if not p:
        raise HTTPException(404, "unknown provider")
    t = time.time()
    try:
        d = llm.chat(p, system_prompt(), [dict(role="user", content="Say hello to me in one short sentence.")], timeout=60)
        return {"ok": True, "reply": d.get("reply") or d.get("command"), "ms": int((time.time() - t) * 1000)}
    except Exception as e:
        return {"ok": False, "error": str(e)[:300]}


@app.get("/api/ai-settings")
def ai_settings_get(sid=Depends(current_user)):
    return llm.settings()


@app.post("/api/ai-settings")
async def ai_settings_set(request: Request, sid=Depends(current_user)):
    return llm.save_settings(await request.json())


@app.post("/api/prefer")
async def prefer(request: Request, sid=Depends(current_user)):
    prefs[sid] = (await request.json()).get("id")
    return {"ok": True}


# ---------- vault (decrypted in the browser only) ----------
@app.get("/api/vault")
def vault(sid=Depends(current_user)):
    return clipvault.get("/api/vault")


@app.get("/healthz")
def healthz():
    return {"ok": True}


STATIC = os.path.join(os.path.dirname(__file__), "..", "static")


@app.middleware("http")
async def no_stale_files(request, call_next):
    """Web views keep old scripts forever unless told otherwise: always revalidate the page's files."""
    r = await call_next(request)
    if request.url.path.startswith("/static/"):
        r.headers["Cache-Control"] = "no-cache"
    return r


app.mount("/static", StaticFiles(directory=STATIC), name="static")


@app.get("/")
def index():
    import hashlib as _h
    html = open(os.path.join(STATIC, "index.html")).read()
    ver = _h.md5(open(os.path.join(STATIC, "jarvis.js"), "rb").read()).hexdigest()[:8]
    return Response(html.replace("/static/jarvis.js", f"/static/jarvis.js?v={ver}"), media_type="text/html", headers={"Cache-Control": "no-cache"})
