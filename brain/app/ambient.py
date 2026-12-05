"""Listening memory (owner's wish, 2026-11-17).

The phone transcribes speech around the owner on the device (Google offline speech, only while someone talks) and
posts the text here. Nothing is acted on by itself: it only gives Jarvis context when the owner asks
("do we have information about that festival?", "what did my friend and I talk about two days ago?").

- raw transcripts: table `ambient`, kept 7 days, then deleted (no audio is ever stored, only text)
- every night (~23:30 local) the day is summarised by the AI into `ambient_days`; summaries are kept
- the agent sees the last few minutes in its Situation; older things are answered by the "heard" skill
"""
import json, logging, re, time, unicodedata
from datetime import datetime, timedelta
import httpx
from rapidfuzz import fuzz
from .engine import skill
from .skills import TZ, db
from . import llm

log = logging.getLogger("jarvis.ambient")
KEEP_DAYS = 7


def tables():
    with db() as c:
        c.execute("create table if not exists ambient (id integer primary key, at real, dev text, text text, lang text)")
        c.execute("create index if not exists ambient_at on ambient(at)")
        c.execute("create table if not exists ambient_days (day text primary key, summary text, n integer, at real)")
        cols = {r[1] for r in c.execute("pragma table_info(ambient)").fetchall()}
        if "src" not in cols:     # where the words came from: room (microphone), media (sound the device itself played), both
            c.execute("alter table ambient add column src text default ''")


tables()


# ---- one room recorder when the phone and laptop are together ----
# Every upload (also empty heartbeats every 30 s) carries net = {ssid, bssid, ip} and room = is it recording the room mic.
# Laptop = the room recorder at home (owner's choice, saves phone battery). The phone is told room=False while the laptop is
# recording the room on the same network (home Wi-Fi / wired, same /24), or while both just heard the same room conversation.
STATE: dict = {}     # kind -> {at, net, room, on}
TOGETHER_FRESH = 90  # seconds a heartbeat counts


def _kind(dev):
    d = (dev or "").lower()
    return "laptop" if d.startswith(("laptop", "windows")) else "phone" if d.startswith(("phone", "android")) else d


# the owner's home: Wi-Fi "Jay shree krishna"; the laptop's wired network shows as "TP-Link_FA3C_5G" (same flat)
HOME = {"jay shree krishna", "tp-link_fa3c_5g", "tp-link_fa3c"}


def _names(n):
    return {x.strip().strip('"').lower() for x in (n.get("ssid"), n.get("lan")) if x} - {"<unknown ssid>", "unknown", ""}


def _same_net(a, b):
    a, b = a or {}, b or {}
    na, nb = _names(a), _names(b)
    if na & nb or (na & HOME and nb & HOME):
        return True
    if a.get("bssid") and a.get("bssid") == b.get("bssid"):
        return True
    ip = lambda n: ".".join(str(n.get("ip") or "").split(".")[:3])
    return bool(ip(a)) and ip(a) == ip(b) and not ip(a).startswith(("100.", "127.", "10.0.2"))


def _overlap(minutes=4):
    """Both devices' ROOM lines say the same thing -> they're in the same room."""
    rows = db().execute("select at, dev, src, text from ambient where at > ? and src in ('room', 'both') order by at",
                        (time.time() - minutes * 60,)).fetchall()
    ph = [r for r in rows if _kind(r["dev"]) == "phone" and len(r["text"]) > 15]
    lp = [r for r in rows if _kind(r["dev"]) == "laptop" and len(r["text"]) > 15]
    hits = sum(1 for a in ph for b in lp if abs(a["at"] - b["at"]) < 60 and fuzz.token_set_ratio(a["text"].lower(), b["text"].lower()) >= 70)
    return hits >= 2


def room_for(dev, net=None, room=None, on=None):
    """Record this device's heartbeat; return (room: should it record the room mic, why).
    Owner's choice (2026-11-18): at home the LAPTOP records the room (saves the phone's battery); the phone records the room
    whenever the laptop isn't recording next to it (away from home, laptop asleep/off, memory off on the laptop)."""
    k = _kind(dev)
    st = STATE.setdefault(k, {})
    st.update(at=time.time(), **({"net": net} if net else {}), **({"room": bool(room)} if room is not None else {}),
              **({"on": bool(on)} if on is not None else {}))
    if k == "laptop":
        out = (True, "main room recorder at home")
    elif k == "phone":
        out = phone_room()
    else:
        out = (True, "room recorder")
    if st.get("answer") != out:
        log.info("ambient room: %s -> %s (%s) net=%s roomOn=%s", k, "record" if out[0] else "pause", out[1], st.get("net"), st.get("room"))
        st["answer"] = out
    return out


def phone_room():
    st, lp = STATE.get("phone") or {}, STATE.get("laptop") or {}
    if not lp or time.time() - lp.get("at", 0) > TOGETHER_FRESH or not lp.get("room", True) or lp.get("on") is False:
        return True, "laptop not recording nearby"
    if _same_net(st.get("net"), lp.get("net")):
        return False, "laptop records the room at home"
    if _overlap():
        return False, "laptop hears the same room"
    return True, "laptop is elsewhere"


def laptop_room():
    return True, "main room recorder at home"


def _unloop(t):
    """Whisper/recogniser loops ("I'm going to get the right. I'm going to get the right. ..."): keep one copy.
    Word-based and linear: the old regex backtracked for minutes on long mixed-script lines (2026-11-19 outage)."""
    w = t.split()
    if len(w) < 3:
        return t
    key = [re.sub(r"[\W_]+", "", x).lower() or x for x in w]
    out, i = [], 0
    while i < len(w):
        for n in range(1, 9):
            reps = 1
            while i + (reps + 1) * n <= len(w) and key[i + reps * n:i + (reps + 1) * n] == key[i:i + n]:
                reps += 1
            if reps >= 3:
                out += w[i:i + n]
                i += reps * n
                break
        else:
            out.append(w[i])
            i += 1
    return " ".join(out)


def _script(ch):
    try:
        return unicodedata.name(ch).split()[0]
    except ValueError:
        return ""


def _garbled(t):
    """Multilingual Whisper on music/noise invents text that jumps between scripts ("फенной लेिजга मेंoothनी",
    Tamil + Urdu in one sentence). Real speech uses one script (plus Latin for English words)."""
    scripts, mixed = set(), 0
    for word in t.split():
        ws = {_script(c) for c in word if c.isalpha()} - {""}
        scripts |= ws
        if len(ws) > 1:
            mixed += 1
    return mixed >= 2 or len(scripts - {"LATIN"}) >= 2


def _own_replies():
    """What Jarvis itself said in the last 5 minutes (its voice gets picked up by the mics / device audio)."""
    try:
        return [r["reply"].lower() for r in db().execute("select reply from history where at > ? and reply != ''", (time.time() - 300,)).fetchall()]
    except Exception:
        return []


def _is_own(t, replies):
    t = t.lower()
    if len(t) < 8:
        return False
    return any(fuzz.partial_ratio(t, r) >= 78 if len(t) <= len(r) else fuzz.partial_ratio(r, t) >= 85 for r in replies)


def add(dev, items, drop_room=False):
    rows = []
    replies = _own_replies()
    for it in items[:1000]:
        t = _unloop(re.sub(r"\s+", " ", str(it.get("text", ""))).strip()[:2000])
        if len(t) < 2:
            continue
        if drop_room and str(it.get("src", "")).lower() == "room":
            continue          # the other device next to it records the room; keep only what this device itself played
        if _garbled(t):
            continue
        if replies and _is_own(t, replies):
            log.info("ambient: dropped Jarvis' own voice from %s", dev)
            continue
        at = float(it.get("at") or time.time())
        if at > 1e12:            # milliseconds from the phone
            at /= 1000
        src = str(it.get("src", "")).lower()
        rows.append((at, str(dev)[:60], t[:2000], str(it.get("lang", ""))[:10], src if src in ("room", "media", "both") else ""))
    if rows:
        with db() as c:
            # a device whose upload timed out sends the same batch again: store each line once
            have = {(r[0], r[1]) for r in c.execute("select at, text from ambient where dev = ? and at between ? and ?",
                                                     (rows[0][1], min(r[0] for r in rows), max(r[0] for r in rows)))}
            rows = [r for r in rows if (r[0], r[2]) not in have]
            c.executemany("insert into ambient (at, dev, text, lang, src) values (?, ?, ?, ?, ?)", rows)
    return len(rows)


def _clock(at):
    return datetime.fromtimestamp(at, TZ).strftime("%H:%M")


def _line(r):
    """'HH:MM [laptop, media] text' - the tag says which device heard it and whether it was the room or the device's own audio."""
    dev = (r["dev"] or "phone").lower()
    dev = "laptop" if dev.startswith(("laptop", "windows")) else "phone" if dev.startswith(("phone", "android")) else dev
    src = {"media": "media playing on it", "both": "room + media", "room": "room"}.get(r["src"] or "", "")
    return f"{_clock(r['at'])} [{dev}{', ' + src if src else ''}] {r['text']}"


def _dedupe(rows):
    """The phone and the laptop often hear the same thing (a video on one is picked up by the other's mic):
    keep one line, preferring the device that PLAYED it (media/both) and the longer text."""
    rows = [dict(r) for r in rows]
    drop = set()
    for i, a in enumerate(rows):
        if i in drop:
            continue
        for j in range(i + 1, len(rows)):
            b = rows[j]
            if b["at"] - a["at"] > 90:
                break
            if j in drop or (a["dev"] or "") == (b["dev"] or ""):
                continue
            if fuzz.token_set_ratio(a["text"].lower(), b["text"].lower()) >= 70:
                rank = lambda r: (r["src"] in ("media", "both"), len(r["text"]))
                drop.add(j if rank(a) >= rank(b) else i)
                if i in drop:
                    break
    return [r for k, r in enumerate(rows) if k not in drop]


def recent(minutes=12, max_chars=1800):
    """The last few minutes as 'HH:MM [device] text' lines (newest last), for the agent's Situation."""
    rows = _dedupe(db().execute("select at, dev, src, text from ambient where at > ? order by at", (time.time() - minutes * 60,)).fetchall())
    out = "\n".join(_line(r) for r in rows)
    return out[-max_chars:]


def cleanup():
    with db() as c:
        n = c.execute("delete from ambient where at < ?", (time.time() - KEEP_DAYS * 86400,)).rowcount
    if n:
        log.info("listening memory: deleted %d transcripts older than %d days", n, KEEP_DAYS)


def _ask(system, user, timeout=25, max_tokens=700):
    """One plain-text answer: several fast free models at once (first good answer wins), then the MacBook's model."""
    out = llm.race([{"role": "system", "content": system}, {"role": "user", "content": user}],
                   timeout=min(timeout, 15), max_tokens=max_tokens, temperature=0.3)
    return out or llm.local_text(system, user, timeout=max(30, timeout * 2), max_tokens=max_tokens)


def _day_bounds(day):
    start = datetime.strptime(day, "%Y-%m-%d").replace(tzinfo=TZ)
    return start.timestamp(), (start + timedelta(days=1)).timestamp()


def _focus(q):
    """Which device / source the question is about: "on my screen", "on my phone", "what was playing on the laptop"."""
    q = q.lower()
    dev = "laptop" if re.search(r"\b(laptop|computer|pc|windows)\b", q) else "phone" if re.search(r"\b(phone|mobile)\b", q) else None
    media = bool(re.search(r"\b(screen|playing|played|video|youtube|reel|reels|watch|watched|watching|music|song|movie|film|clip|insta(gram)?)\b", q))
    return dev, media


def _transcript(a, b, max_chars=14000, dev=None, media=False):
    rows = _dedupe(db().execute("select at, dev, src, text from ambient where at >= ? and at < ? order by at", (a, b)).fetchall())
    if dev:
        rows = [r for r in rows if _line(r).split("] ")[0].split("[")[-1].split(",")[0] == dev] or rows
    if media:
        rows = [r for r in rows if r["src"] in ("media", "both")] or rows
    text = "\n".join(_line(r) for r in rows)
    if len(text) > max_chars:      # keep the start and the end of a very long day
        text = text[:max_chars // 2] + "\n…\n" + text[-max_chars // 2:]
    return text, len(rows)


def summarise(day):
    a, b = _day_bounds(day)
    text, n = _transcript(a, b, 24000)
    if not n:
        return None
    s = _ask("You keep the owner's private diary of what his phone and laptop heard during one day (lines tagged room = microphone, media = audio the device played; him, people near him, TV, "
             "videos). Write a compact summary he can search later: the main conversations (who/what, roughly when), plans, "
             "names, places, numbers, dates, recommendations and anything he might want to look up. Mark TV/video content as such. "
             "Use short bullet lines with times. No preamble.",
             f"Day: {day}\nTranscript (speech recognition, may contain mistakes):\n{text}", timeout=60, max_tokens=1200)
    if s:
        with db() as c:
            c.execute("insert or replace into ambient_days (day, summary, n, at) values (?, ?, ?, ?)", (day, s, n, time.time()))
        log.info("listening memory: summarised %s (%d lines)", day, n)
    return s


def nightly():
    """Called every few minutes by the background loop: summary of today after 23:30, and of any earlier day that
    still has transcripts but no summary (phone was off at night, server restarted...). Then the 7-day cleanup."""
    now = datetime.now(TZ)
    done = {r["day"] for r in db().execute("select day from ambient_days").fetchall()}
    days = []
    for back in range(KEEP_DAYS, 0, -1):
        d = (now - timedelta(days=back)).strftime("%Y-%m-%d")
        if d not in done:
            days.append(d)
    if now.hour == 23 and now.minute >= 30 and now.strftime("%Y-%m-%d") not in done:
        days.append(now.strftime("%Y-%m-%d"))
    for d in days:
        a, b = _day_bounds(d)
        if db().execute("select 1 from ambient where at >= ? and at < ? limit 1", (a, b)).fetchone():
            summarise(d)
    cleanup()


# ---------------- answering "what was said ..." ----------------
WORDS = {"one": 1, "two": 2, "three": 3, "four": 4, "five": 5, "six": 6, "seven": 7, "a couple of": 2, "a few": 3}


def window(q):
    """(start, end, label) for the time the question is about; default: the last 24 hours."""
    now = datetime.now(TZ)
    today = now.replace(hour=0, minute=0, second=0, microsecond=0)
    q = q.lower()
    # "around 5 pm", "at 17:30", "between 4 and 6 pm": that time +-45 min (or the range), today unless "yesterday"
    m = re.search(r"\b(?:between\s+)?(\d{1,2})(?::(\d{2}))?\s*(am|pm)?\s+(?:and|to|-)\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)\b", q) or None
    day = today - timedelta(days=1) if "yesterday" in q else today
    def at(h, mi, ap):
        h = int(h) % 12 + (12 if ap == "pm" else 0) if ap else int(h)
        return day + timedelta(hours=h, minutes=int(mi or 0))
    if m and m.group(6):
        s0, s1 = at(m.group(1), m.group(2), m.group(3) or m.group(6)), at(m.group(4), m.group(5), m.group(6))
        return s0.timestamp(), s1.timestamp(), f"between {s0:%H:%M} and {s1:%H:%M}"
    m = re.search(r"\b(?:around|about|at|near)\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm|o'?clock)?\b", q)
    if m and (m.group(3) or m.group(2)):
        t0 = at(m.group(1), m.group(2), m.group(3) if m.group(3) in ("am", "pm") else None)
        return (t0 - timedelta(minutes=45)).timestamp(), (t0 + timedelta(minutes=45)).timestamp(), f"around {t0:%H:%M}"
    # "17 minutes ago (until now)", "since 2 hours ago", "in the last 20 minutes": from then until now
    m = re.search(r"\b(?:since |from )?(\d+|one|two|three|four|five|ten|twenty|thirty|a couple of|a few|half an?)\s*(minutes?|mins?|hours?)\s+ago\b", q)
    if m:
        n = 0.5 if m.group(1).startswith("half") else int(m.group(1)) if m.group(1).isdigit() else WORDS.get(m.group(1), {"ten": 10, "twenty": 20, "thirty": 30}.get(m.group(1), 1))
        secs = n * (3600 if m.group(2).startswith("hour") else 60)
        return now.timestamp() - secs, now.timestamp(), f"since {m.group(0).replace('since ', '').replace('from ', '')}"
    m = re.search(r"\b(\d+|one|two|three|four|five|six|seven|a couple of|a few) days? ago\b", q)
    if m:
        n = int(m.group(1)) if m.group(1).isdigit() else WORDS[m.group(1)]
        s = today - timedelta(days=n)
        return s.timestamp(), (s + timedelta(days=1)).timestamp(), s.strftime("%A %d %B")
    if "day before yesterday" in q:
        s = today - timedelta(days=2)
        return s.timestamp(), (s + timedelta(days=1)).timestamp(), s.strftime("%A %d %B")
    if "yesterday" in q or "last night" in q:
        s = today - timedelta(days=1)
        return s.timestamp(), today.timestamp() + (6 * 3600 if "last night" in q else 0), "yesterday"
    for i, name in enumerate(["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"]):
        if re.search(rf"\b(on |last )?{name}\b", q):
            back = (now.weekday() - i) % 7 or 7
            s = today - timedelta(days=back)
            return s.timestamp(), (s + timedelta(days=1)).timestamp(), s.strftime("%A")
    m = re.search(r"\b(?:in |for )?(?:the )?(?:last|past) (\d+)\b(?!\s*(?:minutes?|mins?|hours?|days?))", q)
    if m:                                             # "in the last 20" (unit swallowed by the speech recogniser): minutes
        return now.timestamp() - int(m.group(1)) * 60, now.timestamp(), f"the last {m.group(1)} minutes"
    m = re.search(r"\b(last|past) (\d+|one|two|three|a couple of|a few)? ?(hour|hours|minutes?)\b", q)
    if m:
        n = int(m.group(2)) if (m.group(2) or "").isdigit() else WORDS.get(m.group(2) or "one", 1)
        secs = n * (3600 if m.group(3).startswith("hour") else 60)
        return now.timestamp() - secs, now.timestamp(), m.group(0)
    if "this morning" in q:
        return today.timestamp(), today.timestamp() + 12 * 3600, "this morning"
    if "today" in q:
        return today.timestamp(), now.timestamp(), "today"
    if re.search(r"\b(this|last|past) week\b", q):
        return now.timestamp() - KEEP_DAYS * 86400, now.timestamp(), "this week"
    if re.search(r"\b(earlier|recently|so far)\b", q):
        return now.timestamp() - 6 * 3600, now.timestamp(), "the last few hours"
    # no time given ("what did you hear?"): the last hour
    return now.timestamp() - 3600, now.timestamp(), "the last hour"


def answer(question):
    a, b, label = window(question)
    dev, media = _focus(question)
    if media and label == "the last hour":      # "what was on my screen" with no time = the last few minutes
        a, label = time.time() - 15 * 60, "the last 15 minutes"
    text, n = _transcript(a, b, dev=dev, media=media)
    summaries = ""
    if a < time.time() - (KEEP_DAYS - 1) * 86400 or not n:
        rows = db().execute("select day, summary from ambient_days where day >= ? and day <= ? order by day",
                            (datetime.fromtimestamp(a, TZ).strftime("%Y-%m-%d"), datetime.fromtimestamp(b, TZ).strftime("%Y-%m-%d"))).fetchall()
        summaries = "\n\n".join(f"{r['day']}:\n{r['summary']}" for r in rows)
    if not n and not summaries:
        if not db().execute("select 1 from ambient limit 1").fetchone():
            return "My listening memory is empty, sir: it's either off on the phone or hasn't heard anything yet."
        return f"I didn't hear anything around you {label}, sir."
    out = _ask("You are JARVIS. The owner's phone and laptop transcribe speech around him (him, people near him, TV, videos) with speech "
               "recognition. Each line is tagged with the device and the source: 'room' = microphone, 'media playing on it' = audio the "
               "device itself was playing (videos, music, calls on speaker), 'room + media' = both at once. So the notes are often FRAGMENTS: single words, half sentences, mixed Hindi / English / German, misheard words. "
               "Answer his question using ONLY these notes, newest first. Rules: never invent a story or connect unrelated fragments; "
               "if there are only fragments, say honestly that you only caught bits and quote a few of them (translate Hindi briefly); "
               "say roughly when; if it sounds like a video or TV, say so. 'this/that/just now/on my screen' = the NEWEST lines. "
               "Never mention Jarvis' own test sentences or replies as something he listened to. Don't mix different videos/conversations "
               "into one story: name them separately. Brief and spoken (1-4 sentences), address him as sir. "
               "If the notes don't answer it, say you didn't catch that.",
               f"Question: {question}\nTime: {label}\n" + (f"Transcript:\n{text}\n" if n else "") + (f"Daily summaries:\n{summaries}\n" if summaries else ""))
    return out or "I couldn't go through my listening memory just now, sir. The AI didn't answer."


@skill("heard",
       [r"\bwhat (?:did|was|were) (?:i|we|he|she|they|my \w+|the \w+|you)\b.*\b(?:talk|talking|say|saying|said|discuss|discussing|mention|mentioned|about)\b.*\b(?:ago|yesterday|today|earlier|this morning|last night|last week|monday|tuesday|wednesday|thursday|friday|saturday|sunday|last hour|last \d+ (?:minutes|hours))\b",
        r"\b(?:conversation|talk|chat) (?:i had )?with (?:my )?\w+.*\b(?:ago|yesterday|today|earlier|this morning|last night)\b",
        r"\bwhat (?:did|do|have|were) you (?:just )?(?:hear|heard|listen(?:ed)?|listening)\b",
        # speech recognition often hears "hear" as wear / here / do here / hair: with a time ("in the last 20"), it's this
        r"\bwhat (?:did|do|have) you (?:just )?(?:wear|here|do here|hair|her|year|hire|heat)\b.*\b(?:last|past|ago|minutes?|hours?|today|earlier|around)\b",
        r"\bwhat (?:was|is) (?:going on|happening|said) (?:here |around )?(?:in|during|for) (?:the )?(?:last|past)\b",
        r"\bwhat (?:was|is|has been) (?:going on|being said|said|playing|on) (?:around|here|in the room|near me)\b",
        r"\b(?:did|do|can) you hear (?:that|what|anything|this)\b",
        r"\b(?:listening memory|what was said|what did (?:they|he|she) say)\b",
        r"\bwhat (?:did |have )?(?:people|they|someone|somebody|everyone|anyone|the people)\b.*\b(?:say|said|saying|talk|talked|talking|discuss)",
        r"\b(?:tell me|summari[sz]e|repeat)\b.*\b(?:said|heard|conversation|talk)\b.*\b(?:around|near|here|last|ago|earlier|today)\b",
        r"\bwhat (?:was|is) (?:being )?(?:said|discussed|talked about)\b"],
       ["what did my friend and i talk about two days ago", "what was that conversation yesterday", "what did you hear today",
        "what did you listen", "what did you hear", "what was going on around me"],
       help="Listening memory: “what did my friend and I talk about two days ago”", group="General", priority=3)
def heard(s, text):
    # the speech recogniser's usual slips for "hear" -> fix before the AI reads the question
    q = re.sub(r"\bwhat (did|do|have) you (?:just )?(?:wear|here|do here|hair|her|year|hire|heat)\b", r"what \1 you hear", text, flags=re.I)
    return dict(say=answer(q))


@skill("memory_status",
       [r"\b(?:is|are) (?:the |my |your )?(?:listening )?memory (?:on|working|running|active|enabled)\b",
        r"\b(?:are|r) you (?:still )?(?:listening|recording|transcribing)(?: (?:to|in) (?:the room|everything|my surroundings|around))?\b",
        r"\bis (?:the )?listening memory\b"],
       ["is the memory on", "are you listening"], help="“is the listening memory on?”", group="General", priority=4)
def memory_status(s, text):
    row = db().execute("select max(at) a from ambient").fetchone()
    last = row["a"] if row and row["a"] else 0
    if not last:
        return dict(say="Listening memory hasn't heard anything yet, sir. Check that it's on in Jarvis settings.")
    ago = time.time() - last
    when = "just now" if ago < 120 else f"{int(ago // 60)} minutes ago" if ago < 3600 else f"at {_clock(last)}"
    if ago < 1800:
        return dict(say=f"Yes, sir. Listening memory is on; the last thing I heard was {when}.")
    return dict(say=f"Listening memory may be paused, sir: the last thing I heard was {when}. Say resume listening memory to switch it on.")


@skill("ambient_toggle",
       [r"\b(?P<op>stop|pause|turn off|disable|switch off|start|resume|turn on|enable|switch on)\b.*\b(?:listening memory|listening to (?:the room|everything|my surroundings)|ambient (?:listening|memory)|room memory)\b"],
       ["pause listening memory", "turn on listening memory"], help="“pause listening memory” / “resume listening memory”", group="General", priority=4)
def ambient_toggle(s, text):
    on = s.get("op", "") in ("start", "resume", "turn on", "enable", "switch on")
    return dict(say="Listening memory is on, sir." if on else "Listening memory paused, sir. I'm not keeping anything until you turn it back on.",
                native=dict(action="ambient.set", args=dict(on=on), kind="phone", also=["laptop"]))


DEV = {"phone": "phone", "mobile": "phone", "laptop": "laptop", "computer": "laptop", "pc": "laptop", "ipad": "ipad", "tablet": "ipad"}


@skill("open_url",
       [r"^(?:open|show|launch|go to|load)\s+(?:the (?:site|page|link|website)\s+)?(?P<url>https?://\S+|(?:www\.)?[a-z0-9-]+(?:\.[a-z0-9-]+)+(?:/\S*)?)"
        r"(?:\s+on\s+(?:my\s+|the\s+)?(?P<dev>phone|mobile|laptop|computer|pc|ipad|tablet))?$"],
       [], help="“open eventim.de on my laptop”", group="Phone & devices", priority=2)
def open_url(s, text):
    url = s["url"].rstrip(".,")
    if not url.startswith("http"):
        url = "https://" + url
    kind = DEV.get(s.get("dev") or "", "phone")
    return dict(say=f"Opening it on your {kind}, sir.", native=dict(action="url.open", args=dict(url=url), kind=kind))
