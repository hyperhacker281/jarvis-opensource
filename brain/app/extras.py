"""Jarvis 3 extras: morning briefing, long-term memory, smart reminders (place / after this song), server watchdog,
voice ID, and quick replies (sentence chunks + voice made ahead of time).
Skills here register with the same @skill decorator; the async parts (briefing, background loop) are called from main.py."""
import asyncio, json, logging, re, time
from datetime import datetime, timedelta
import httpx
import math
from rapidfuzz import fuzz, process, utils
from .engine import skill
from .skills import CLIENT, TZ, L, db, sure, all_apps, mem, players, ago
from . import devices
from .phone import after

log = logging.getLogger("jarvis.extras")
P = utils.default_process


def kv_get(k, default=None):
    row = db().execute("select v from kv where k = ?", (k,)).fetchone()
    if not row:
        return default
    try:
        return json.loads(row[0])
    except ValueError:
        return default


def kv_set(k, v):
    with db() as c:
        c.execute("insert or replace into kv (k, v) values (?, ?)", (k, json.dumps(v)))


def tables():
    with db() as c:
        c.execute("create table if not exists reminders (id integer primary key, text text, kind text, place text, song text, "
                  "dev text, due real, at real, done real)")
        c.execute("create table if not exists voiceprints (id integer primary key, emb text, secs real, at real)")
        c.execute("create table if not exists alerts (id integer primary key, key text, text text, at real, sent real)")


tables()

# skills that run straight away (no AI round trip): they are exact, and the AI would only slow them down
# fast lane: commands that need no thinking; the result is worded by the fast model in one short call
QUICK = {"weather", "time", "date", "battery", "volume", "flashlight", "timer", "alarm", "reminder", "list_reminders", "cancel_reminder",
         "remember", "notes", "recall", "forget_fact", "call", "sms", "whatsapp_send", "whatsapp_read", "now_playing", "server_health",
         "apps_status", "storage", "calendar", "calendar_add", "set_city", "place_reminder", "song_reminder", "mark_place", "lock", "open_app"}
# clear, unambiguous commands: run at once, no AI choosing (a small fast model picked "top songs" for "what did you listen?")
EXACT = {"heard", "memory_status", "ambient_toggle", "open_url", "phone_setting", "brightness", "mail_send", "mail_read", "mail_search"}
DIRECT = {"heard", "ambient_toggle", "open_url", "phone_setting", "brightness", "mail_send", "mail_read", "mail_search", "briefing", "set_city", "recall", "forget_fact", "remember", "notes", "place_reminder", "song_reminder", "mark_place",
          "list_reminders", "cancel_reminder", "watchdog", "voice_enroll", "voice_off", "voice_status", "time", "date", "battery",
          "volume", "flashlight", "timer", "alarm", "now_playing", "server_health", "apps_status", "storage"}


# ======================= 1. quick replies =======================
def chunks(text):
    """Same split as the phone: a short first piece (it plays while the rest is made), then ~sentences."""
    out = []
    for raw in (m.strip() for m in re.findall(r"[^.!?;]+[.!?;]*", text or "")):
        if not raw:
            continue
        s = raw
        if not out and len(s) > 70:
            i = s.find(", ", 18)
            if 0 < i < 70:
                out.append(s[:i + 1]); s = s[i + 2:]
        if out and len(out[-1]) + len(s) < 60:
            out[-1] = out[-1] + " " + s
        else:
            out.append(s)
    return out


async def prewarm(ears, parts, speeds=(1.02,)):
    """Make the first pieces of the reply's voice now, while the reply travels to the device: /speak then answers from cache."""
    async def one(t, sp):
        try:
            async with httpx.AsyncClient(timeout=30) as c:
                await c.post(f"{ears}/speak", data={"text": t, "voice": "george", "speed": str(sp)})
        except Exception:
            pass
    for t in parts[:2]:
        if len(t) <= 120:
            for sp in speeds:
                await one(t, sp)


# ======================= 3. memory =======================
def facts(limit=40):
    rows = db().execute("select text, at from notes order by id desc limit ?", (limit,)).fetchall()
    return [r["text"] for r in rows]


def memory_prompt():
    f = facts()
    if not f:
        return ""
    return ("\nThings the owner asked you to remember (use them to answer; newest first): " + " | ".join(f) +
            "\nTo store a new fact run 'remember that <fact>'; to delete one run 'forget <fact>'.")


def _find_fact(q, floor=60):
    rows = db().execute("select id, text from notes order by id desc limit 200").fetchall()
    if not rows:
        return None, 0
    q = re.sub(r"\b(my|the|is|what|was|when|where|do|you|remember|i|told|about)\b", " ", q.lower())
    best = process.extractOne(q, [r["text"] for r in rows], scorer=fuzz.token_set_ratio, processor=P)
    if best and best[1] >= floor:
        return rows[best[2]], best[1]
    return None, 0


@skill("recall", [r"^(?:what is|what's|whats|when is|where is|where did i (?:park|put|leave)|what was|do you remember|tell me)\s+(?:my |our |the )?(?P<q>.+?)\??$"],
       [], help="Memory: “remember my locker code is 4312” then “what's my locker code”", group="General", priority=-5)
def recall(s, text):
    row, score = _find_fact(s["q"], floor=80)
    if not row:
        return dict(say="", miss=True)
    return dict(say=f'You told me: {row["text"]}.')


@skill("forget_fact", [r"^forget (?:that |about |my |the )?(?P<q>.+)$"], [], group="General", priority=-1)
def forget_fact(s, text):
    if re.fullmatch(r"(?:the )?(?:last|latest) note", s["q"]):
        with db() as c:
            c.execute("delete from notes where id = (select max(id) from notes)")
        return dict(say="Deleted the last note.")
    if re.search(r"\bmy voice\b", s["q"]):
        return voice_off(s, text)
    row, score = _find_fact(s["q"], floor=65)
    if not row:
        return dict(say=f'I have nothing saved about {s["q"]}.')
    with db() as c:
        c.execute("delete from notes where id = ?", (row["id"],))
    return dict(say=f'Forgotten: {row["text"]}.')


# ======================= 2. morning briefing =======================
CITY_DEFAULT = dict(name="Berlin", lat=52.52, lon=13.41)


@skill("set_city", [r"^(?:my city is|i live in|i am in|i'm in|set (?:my )?(?:city|location|weather location) to|use weather for)\s+(?P<c>[a-z .'-]+)$"], [],
       help="Weather city for the briefing: “my city is Munich”", group="General", priority=2)
def set_city(s, text):
    r = httpx.get("https://geocoding-api.open-meteo.com/v1/search", params=dict(name=s["c"].strip(), count=1), timeout=8).json()
    if not r.get("results"):
        return dict(say=f'I couldn\'t find a place called {s["c"]}.')
    g = r["results"][0]
    kv_set("city", dict(name=g["name"], lat=g["latitude"], lon=g["longitude"]))
    return dict(say=f'{sure()} I\'ll use the weather for {g["name"]}, {g.get("country", "")}.')


WMO = {0: "clear", 1: "mostly clear", 2: "partly cloudy", 3: "cloudy", 45: "foggy", 48: "foggy", 51: "drizzly", 53: "drizzly", 55: "drizzly",
       61: "light rain", 63: "rain", 65: "heavy rain", 66: "freezing rain", 67: "freezing rain", 71: "light snow", 73: "snow", 75: "heavy snow",
       77: "snow", 80: "showers", 81: "showers", 82: "heavy showers", 85: "snow showers", 86: "snow showers", 95: "thunderstorms", 96: "thunderstorms", 99: "thunderstorms"}


def weather():
    c = kv_get("city") or CITY_DEFAULT
    d = httpx.get("https://api.open-meteo.com/v1/forecast", timeout=8, params=dict(
        latitude=c["lat"], longitude=c["lon"], current="temperature_2m,weather_code", timezone="auto", forecast_days=1,
        daily="temperature_2m_max,temperature_2m_min,precipitation_probability_max,weather_code")).json()
    cur, day = d["current"], d["daily"]
    rain = day["precipitation_probability_max"][0] or 0
    now, today = WMO.get(cur["weather_code"], "mixed"), WMO.get(day["weather_code"][0], "mixed")
    say = (f'It\'s {round(cur["temperature_2m"])} degrees with {now} in {c["name"]} right now. '
           f'Today should stay between {round(day["temperature_2m_min"][0])} and {round(day["temperature_2m_max"][0])}'
           + (f', and there\'s a {rain} percent chance of rain, so take an umbrella.' if rain >= 50 else
              f', with a {rain} percent chance of rain.' if rain >= 30 else ', and it should stay dry.'))
    return say, dict(title=f'Weather · {c["name"]}', sub=f'{round(cur["temperature_2m"])}° now · {round(day["temperature_2m_min"][0])}–{round(day["temperature_2m_max"][0])}° · rain {rain}%')


@skill("weather", [r"\b(weather|forecast|temperature)\b(?!.*\b(in|at|for) (?!my\b|here\b|today\b|tomorrow\b)[a-z])",
                   r"\b(is it|will it) (going to )?(rain|snow|be (cold|hot|warm|sunny))\b", r"\bdo i need an? (umbrella|jacket|coat)\b",
                   r"\bhow (cold|hot|warm) is it\b"],
       ["what's the weather", "will it rain today"], help="Weather where you are: “what's the weather”", group="General", priority=1)
def weather_now(s, text):
    say, card = weather()
    return dict(say=say, card=card)


@skill("briefing", [r"^good morning$", r"\b(morning|daily) (briefing|brief|update|report)\b", r"^brief me\b", r"\bwhat does my day look like\b",
                    r"\bwhat is (?:my|the) day( looking like)?\b", r"^(?:give me )?(?:my|the|a) briefing\b"],
       ["good morning", "brief me"], help="Briefing: “good morning” / “brief me” (weather, calendar, WhatsApp, reminders, music, server)", group="General", priority=3)
def briefing(s, text):
    return dict(say="", brief=True)


async def _phone(action, args, timeout=8):
    did, _ = devices.find("phone", action)
    if not did:
        return None
    try:
        r = await devices.run(did, action, args, timeout=timeout)
        return r if r.get("ok") else None
    except Exception:
        return None


async def build_briefing():
    now = datetime.now(TZ)
    greet = "Good morning" if now.hour < 12 else "Good afternoon" if now.hour < 18 else "Good evening"
    start = datetime(now.year, now.month, now.day, tzinfo=TZ)

    async def wx():
        return await asyncio.to_thread(weather)

    async def cal():
        r = await _phone("calendar.list", {"from": now.isoformat(), "to": (start + timedelta(days=1)).isoformat()})
        if r is None:
            return None
        seen, ev = set(), []
        for e in r.get("data") or []:
            k = (e.get("title") or "").strip().lower()
            if k and k not in seen:
                seen.add(k); ev.append(e)
        return ev

    async def wa():
        r = await _phone("whatsapp.read", dict(chat="", limit=30))
        return None if r is None else (r.get("data") or [])

    async def music():
        from .skills import discover
        return (await asyncio.to_thread(discover, {}, "")).get("card", {}).get("items", [])

    async def server():
        apps = await asyncio.to_thread(all_apps)
        return [a["name"] + (" (up, but reporting unhealthy)" if a["status"].startswith("degraded") else "") for a in apps if not a["status"].startswith("running")]

    res = await asyncio.gather(*(asyncio.wait_for(f(), 10) for f in (wx, cal, wa, music, server)), return_exceptions=True)
    w, ev, msgs, disc, bad = [None if isinstance(x, BaseException) else x for x in res]
    for x in res:
        if isinstance(x, BaseException):
            log.info("briefing part failed: %r", x)
    say = [f"{greet}, sir. It's {now.strftime('%A, %-d %B')}, {now.strftime('%-I:%M %p')}."]
    items = []
    if w:
        say.append(w[0]); items.append(dict(title=w[1]["title"], sub=w[1]["sub"]))
    if ev is None:
        say.append("I couldn't reach your phone for the calendar.")
    elif not ev:
        say.append("Your calendar is clear for the rest of today.")
    else:
        def t(e):
            return "all day" if e.get("allDay") else "at " + datetime.fromisoformat(e["start"]).astimezone(TZ).strftime("%-I:%M %p")
        say.append(f'You have {len(ev)} {"event" if len(ev) == 1 else "events"}: ' + "; ".join(f'{e["title"]} {t(e)}' for e in ev[:4]) + ".")
        items += [dict(title=e["title"], sub="📅 " + t(e)) for e in ev[:8]]
    rem = due_today()
    if rem:
        say.append(f'Reminders: ' + "; ".join(r["text"] for r in rem[:3]) + ".")
        items += [dict(title=r["text"], sub="⏰ reminder") for r in rem[:5]]
    if msgs:
        chats = list(dict.fromkeys(m["chat"] for m in msgs))
        say.append(f'{len(msgs)} WhatsApp {"message" if len(msgs) == 1 else "messages"} from ' + ", ".join(chats[:3]) +
                   (f" and {len(chats) - 3} more" if len(chats) > 3 else "") + ".")
        items += [dict(title=c, sub="💬 WhatsApp") for c in chats[:5]]
    if disc:
        say.append(f"Your weekly discovery has {len(disc)} new songs waiting.")
    if bad is not None:
        down = [b for b in bad if "unhealthy" not in b]
        sick = [b.split(" (")[0] for b in bad if "unhealthy" in b]
        if not bad:
            say.append("All your apps are running.")
        if down:
            say.append(f'Heads up: {", ".join(down[:3])} {"is" if len(down) == 1 else "are"} not running.')
        if sick:
            say.append(f'{", ".join(sick[:3])} {"is" if len(sick) == 1 else "are"} up but reporting unhealthy.')
    al = recent_alerts(12 * 3600)
    if al:
        say.append(f'Overnight the watchdog noted: {al[0]["text"]}' + (f" and {len(al) - 1} more." if len(al) > 1 else "."))
    return dict(say=" ".join(say), card=L("Your briefing", items), skill="briefing")


# ======================= 4. smart reminders =======================
PLACE = r"(?P<place>home|work|the office|office|college|university|uni|school|the gym|gym|campus|the lab|lab)"
ARRIVE = r"(?:get|arrive|reach|am|come|go)\s+(?:back\s+)?(?:to\s+|at\s+)?"


def place_name(p):
    p = re.sub(r"^the ", "", p or "").strip()
    return {"office": "work", "uni": "university", "campus": "university", "college": "university"}.get(p, p)


def places():
    return kv_get("places", {})


@skill("place_reminder", [rf"^remind me (?:to |about )?(?P<t>.+?) (?P<ev>when|once|as soon as|after) i {ARRIVE}{PLACE}$",
                          rf"^remind me (?:to |about )?(?P<t>.+?) (?P<ev2>when|once|as soon as) i (?:leave|go out of|get out of|exit) {PLACE}$",
                          rf"^(?:when|once) i (?:get|arrive|reach|am|come) (?:back )?(?:to |at )?{PLACE},? remind me (?:to |about )?(?P<t>.+)$",
                          rf"^(?:when|once) i (?P<lv>leave) {PLACE},? remind me (?:to |about )?(?P<t>.+)$"],
       ["remind me to take out the trash when i get home"], help="Place reminders: “remind me to call mom when I get home / when I leave work”",
       group="Phone & devices", priority=5)
def place_reminder(s, text):
    place = place_name(s["place"])
    kind = "leave" if s.get("ev2") or s.get("lv") else "arrive"
    with db() as c:
        c.execute("insert into reminders (text, kind, place, at) values (?, ?, ?, ?)", (s["t"].strip(), kind, place, time.time()))
    known = place in places()
    tail = "" if known else (f" One thing: I don't know your {place} yet. Next time you're there on its Wi-Fi, say “this is {place}”.")
    where = "home" if place == "home" else place if place == "work" else "the " + place
    verb = "leave" if kind == "leave" else "get home" if place == "home" else "get to"
    return dict(say=f'{sure()} I\'ll remind you to {s["t"].strip()} when you {verb}{"" if verb == "get home" else " " + where}.{tail}')


@skill("mark_place", [rf"^(?:this is|i am at|i'm at|we are at|remember this (?:place|wifi|network) as|set this (?:place |wifi )?as)\s+(?:my\s+)?{PLACE}(?: now)?$",
                      rf"^(?:i am|i'm) (?:at )?{PLACE} now$"], [], help="“this is home” (remembers this Wi-Fi as home)", group="Phone & devices", priority=4)
def mark_place(s, text):
    place = place_name(s["place"])
    return dict(native=dict(action="place.mark", args=dict(name=place), kind=None if "place.mark" in (CLIENT.get().get("caps") or []) else "phone"),
                after="place_marked", ctx=dict(place=place))


@after("place_marked")
def _place_marked(r, ctx):
    if not r["ok"]:
        e = r.get("error") or ""
        return dict(say="Connect the phone to this place's Wi-Fi first, sir." if "wifi" in e else
                    "I need the Jarvis app update on your phone for that, sir." if "unsupported" in e else f"I couldn't save this place: {e or 'unknown error'}.")
    p = places(); p[ctx["place"]] = dict(at=time.time(), label=(r.get("data") or {}).get("label"))
    kv_set("places", p)
    n = db().execute("select count(*) from reminders where place = ? and done is null", (ctx["place"],)).fetchone()[0]
    lab = (r.get("data") or {}).get("label")
    return dict(say=f'Got it. This Wi-Fi{" (" + lab + ")" if lab else ""} is now {ctx["place"]}.' + (f" {n} reminders are waiting for it." if n else ""))


@skill("song_reminder", [r"^remind me (?:to |about )?(?P<t>.+?) (?:after|when|once) (?:this|the|the current) (?:song|track) (?:ends|is over|finishes|is done)?$",
                         r"^(?:after|when|once) (?:this|the current) (?:song|track)(?: ends| is over| finishes)?,? remind me (?:to |about )?(?P<t>.+)$",
                         r"^remind me (?:to |about )?(?P<t>.+?) after this (?:song|track)$"],
       ["remind me to stretch after this song"], help="“remind me to stretch after this song”", group="Phone & devices", priority=5)
def song_reminder(s, text):
    playing = [d for d in players() if (d.get("state") or {}).get("playing") and (d.get("state") or {}).get("song")]
    if not playing:
        return dict(say="Nothing is playing right now, sir. I can remind you at a time instead.")
    d = playing[0]; st = d["state"]
    left = max(5.0, float(st.get("dur") or 240) - float(st.get("pos") or 0))
    with db() as c:
        c.execute("insert into reminders (text, kind, song, dev, due, at) values (?, 'song', ?, ?, ?, ?)",
                  (s["t"].strip(), st["song"]["id"], d["id"], time.time() + left + 60, time.time()))
    return dict(say=f'{sure()} When {st["song"]["title"]} ends, about {max(1, round(left / 60))} {"minute" if round(left / 60) <= 1 else "minutes"} from now, I\'ll remind you to {s["t"].strip()}.')


@skill("list_reminders", [r"\b(what|which|any|my|list|show)\b.*\breminders?\b"], ["what reminders do i have"], group="Phone & devices", priority=-2)
def list_reminders(s, text):
    rows = db().execute("select * from reminders where done is null order by id").fetchall()
    if not rows:
        return dict(say="No place or song reminders waiting, sir. Timed reminders are in your calendar.")
    def desc(r):
        return {"arrive": "when you get home" if r["place"] == "home" else f'when you get to {r["place"]}', "leave": f'when you leave {r["place"]}', "song": "after the song"}.get(r["kind"], "")
    return dict(say=f"{len(rows)} waiting: " + "; ".join(f'{r["text"]} {desc(r)}' for r in rows[:4]) + ".",
                card=L("Reminders", [dict(title=r["text"], sub=desc(r)) for r in rows]))


@skill("cancel_reminder", [r"^(?:cancel|delete|remove|clear) (?:the |my )?(?:reminder (?:to |about )?(?P<q>.+)|(?P<all>all) (?:my )?reminders|reminders?)$"], [], group="Phone & devices", priority=1)
def cancel_reminder(s, text):
    rows = db().execute("select * from reminders where done is null").fetchall()
    if not rows:
        return dict(say="There are no reminders to cancel.")
    if s.get("all"):
        with db() as c:
            c.execute("update reminders set done = ? where done is null", (time.time(),))
        return dict(say=f"Cancelled all {len(rows)} reminders.")
    q = s.get("q") or ""
    best = process.extractOne(q, [r["text"] for r in rows], scorer=fuzz.token_set_ratio, processor=P) if q else (None, 100, len(rows) - 1)
    if not best or best[1] < 60:
        return dict(say=f"I don't have a reminder about {q}.")
    r = rows[best[2]]
    with db() as c:
        c.execute("update reminders set done = ? where id = ?", (time.time(), r["id"]))
    return dict(say=f'Cancelled the reminder to {r["text"]}.')


def due_today():
    return [dict(r) for r in db().execute("select * from reminders where done is null and kind in ('arrive','leave')").fetchall()][:5]


async def deliver(title, body, speak=True):
    """Notification on the phone (+ Jarvis says it, if the app can)."""
    did, d = devices.find("phone", "notify")
    if not did:
        return False
    try:
        await devices.run(did, "notify", dict(title=title, body=body), timeout=10)
        if speak and "say" in d["caps"]:
            await devices.run(did, "say", dict(text=body), timeout=10)
        return True
    except Exception as e:
        log.info("deliver: %s", e)
        return False


async def place_event(place, event):
    """The phone joined / left a known place's Wi-Fi."""
    kind = "arrive" if event == "arrive" else "leave"
    rows = db().execute("select * from reminders where done is null and kind = ? and place = ?", (kind, place)).fetchall()
    log.info("place %s %s: %d reminders", place, event, len(rows))
    for r in rows:
        if await deliver("Reminder", f'Sir, a reminder: {r["text"]}.'):
            with db() as c:
                c.execute("update reminders set done = ? where id = ?", (time.time(), r["id"]))
    return len(rows)


async def song_check():
    rows = db().execute("select * from reminders where done is null and kind = 'song'").fetchall()
    if not rows:
        return
    try:
        devs = {d["id"]: d for d in await asyncio.to_thread(players)}
    except Exception:
        devs = {}
    for r in rows:
        st = (devs.get(r["dev"]) or {}).get("state") or {}
        song = (st.get("song") or {}).get("id")
        if song != r["song"] or not st.get("playing") or time.time() > (r["due"] or 0):
            if await deliver("Reminder", f'Sir, the song has ended. A reminder: {r["text"]}.'):
                with db() as c:
                    c.execute("update reminders set done = ? where id = ?", (time.time(), r["id"]))


# ======================= 5. server watchdog =======================
WD = dict(apps={}, bad_since={}, deploys={}, last_deploy_check=0, mem_high=0, load_high=0, disk_warned=0)


def add_alert(key, text):
    with db() as c:
        c.execute("insert into alerts (key, text, at) values (?, ?, ?)", (key, text, time.time()))


def recent_alerts(window):
    return [dict(r) for r in db().execute("select * from alerts where at > ? order by id desc", (time.time() - window,)).fetchall()]


def failed_deploys():
    """New failed deployments since the last check (Coolify keeps a list per application)."""
    from .services import coolify
    out = []
    for a in coolify("GET", "/applications"):
        try:
            r = coolify("GET", f'/deployments/applications/{a["uuid"]}?skip=0&take=3')
        except Exception:
            continue
        for d in (r.get("deployments") if isinstance(r, dict) else r) or []:
            key = d.get("deployment_uuid") or d.get("id")
            if d.get("status") == "failed" and key not in WD["deploys"]:
                WD["deploys"][key] = time.time()
                out.append(a["name"])
    return out


def watch_once():
    alerts = []
    try:
        apps = all_apps()
        now = time.time()
        for a in apps:
            ok = a["status"].startswith("running")
            was = WD["apps"].get(a["name"])
            if was is None and not ok:                   # already down when Jarvis started: known, no alert
                WD["bad_since"][a["name"]] = -1
            elif not ok:
                WD["bad_since"].setdefault(a["name"], now)
            else:
                if was is False and a["name"] in WD["bad_since"] and WD["bad_since"][a["name"]] < 0:
                    alerts.append(("app_ok:" + a["name"], f'{a["name"]} is running again.'))
                WD["bad_since"].pop(a["name"], None)
            # alert once it has been down for 2 checks (deploys briefly restart things)
            since = WD["bad_since"].get(a["name"])
            if since and since > 0 and now - since > 100:
                alerts.append(("app_down:" + a["name"], f'{a["name"]} is {a["status"].replace(":", ", ") or "down"}.'))
                WD["bad_since"][a["name"]] = -1          # alerted
            WD["apps"][a["name"]] = ok
    except Exception as e:
        log.info("watchdog apps: %s", e)
    import shutil, os
    du = shutil.disk_usage("/storage")
    if (du.free < 15 * 2**30 or du.free / du.total < 0.08) and time.time() - WD["disk_warned"] > 6 * 3600:
        WD["disk_warned"] = time.time()
        alerts.append(("disk", f"The server disk is nearly full: {du.free / 2**30:.0f} gigabytes left."))
    m = mem()
    used = (m["MemTotal"] - m["MemAvailable"]) / m["MemTotal"]
    WD["mem_high"] = WD["mem_high"] + 1 if used > 0.93 else 0
    if WD["mem_high"] == 3:
        alerts.append(("mem", f"Server memory has been above 93 percent for 3 minutes ({used * 100:.0f} percent)."))
    l5 = float(open("/proc/loadavg").read().split()[1])
    cpus = os.cpu_count() or 4
    WD["load_high"] = WD["load_high"] + 1 if l5 > cpus * 1.5 else 0
    if WD["load_high"] == 5:
        alerts.append(("load", f"The server has been overloaded for 5 minutes (load {l5:.1f} on {cpus} cores)."))
    if time.time() - WD["last_deploy_check"] > 300:
        first = WD["last_deploy_check"] == 0
        WD["last_deploy_check"] = time.time()
        try:
            names = failed_deploys()
            if not first:      # the first pass only learns the old failures
                alerts += [("deploy:" + n, f"A deployment of {n} failed.") for n in names]
        except Exception as e:
            log.info("watchdog deploys: %s", e)
    return alerts


@skill("watchdog", [r"\b(any|recent|server|watchdog) (alerts?|problems?|issues?|warnings?)\b", r"\bwhat did the watchdog\b", r"\banything wrong with (the|my) server\b"],
       ["any server problems"], help="Server watchdog: tells you when an app goes down, the disk fills or a deploy fails; “any server alerts?”", group="Server", priority=1)
def watchdog(s, text):
    al = recent_alerts(24 * 3600)
    if not al:
        return dict(say="No server problems in the last 24 hours, sir. I'm keeping an eye on it.")
    return dict(say=f"{len(al)} in the last day. Latest: {al[0]['text']}", card=L("Watchdog (24 h)", [dict(title=a["text"], sub=ago(a["at"])) for a in al[:15]]))


async def background():
    """Every 30 s: song reminders; every 60 s: the watchdog. Alerts go to the phone as notifications."""
    tick = 0
    await asyncio.sleep(20)
    while True:
        try:
            await song_check()
            if tick % 10 == 0:          # every 5 minutes: nightly summary / 7-day cleanup of the listening memory
                from . import ambient
                await asyncio.to_thread(ambient.nightly)
            if tick % 20 == 1:          # every 10 minutes: email contact directory (full once, then daily)
                from . import mail
                await asyncio.to_thread(mail.daily)
            if tick % 2 == 0:
                for key, text in await asyncio.to_thread(watch_once):
                    add_alert(key, text)
                    log.info("watchdog: %s", text)
                # anything not yet delivered (phone was offline) goes out now
                for a in db().execute("select * from alerts where sent is null and at > ?", (time.time() - 6 * 3600,)).fetchall():
                    if await deliver("Jarvis · Server", a["text"], speak=False):
                        with db() as c:
                            c.execute("update alerts set sent = ? where id = ?", (time.time(), a["id"]))
        except Exception as e:
            log.warning("background: %s", e)
        tick += 1
        await asyncio.sleep(30)


# ======================= 8. voice ID =======================
ENROLL_LINES = ["Say: Jarvis, this is my voice, and only I give you orders.",
                "Now say: play some music and tell me what is on my calendar tomorrow.",
                "Last one. Say: WhatsApp Rahul saying I'll be there in ten minutes."]
VOICE = __import__("contextvars").ContextVar("voice", default=None)   # this request's voiceprint check: None = no audio (typed)


def unit(v):
    n = math.sqrt(sum(x * x for x in v)) or 1.0
    return [x / n for x in v]


def dot(a, b):
    return sum(x * y for x, y in zip(a, b))


def prints():
    return [unit(json.loads(r["emb"])) for r in db().execute("select emb from voiceprints").fetchall()]


def enrolled():
    return bool(db().execute("select 1 from voiceprints limit 1").fetchone()) and kv_get("voice_on", True)


def centroid():
    ps = prints()
    return unit([sum(col) / len(ps) for col in zip(*ps)])


def threshold():
    return float(kv_get("voice_threshold", 0.5))


def score(emb):
    return dot(unit(emb), centroid())


def finish_enrollment(samples):
    """All sentences recorded: replace the old voiceprint in one go. Threshold from how alike his own samples are."""
    with db() as c:
        c.execute("delete from voiceprints")
        for emb, secs in samples:
            c.execute("insert into voiceprints (emb, secs, at) values (?, ?, ?)", (json.dumps([float(x) for x in emb]), secs, time.time()))
    ps = prints(); c = centroid()
    own = min(dot(p, c) for p in ps)
    kv_set("voice_threshold", round(max(0.4, min(0.6, own - 0.2)), 2))
    kv_set("voice_on", True)


@skill("voice_enroll", [r"\b(learn|enroll|enrol|register|train|record|set up|setup|redo|relearn|re-learn|reset|recalibrate|calibrate)\b.*\bmy voice\b",
                        r"\b(set up|setup|redo|reset|recalibrate|calibrate) (my )?voice (id|identification|recognition)\b", r"^voice id( setup)?$"],
       [], help="Voice ID: “learn my voice” — then only your voice can send messages or restart apps",
       group="General", priority=4)
def voice_enroll(s, text):
    # already set up: never start over by accident (the old voiceprint stays until a new setup is complete)
    if enrolled() and not re.search(r"\b(redo|relearn|re-learn|reset|again|recalibrate|new)\b", text):
        return dict(say=f"Your voice ID is already set up, sir ({len(prints())} samples). Say “redo my voice ID” if you want to record it again.")
    return dict(say="Right, sir. I'll learn your voice from three sentences. Any other command stops this. " + ENROLL_LINES[0],
                skill="voice_enroll", pending=dict(kind="enroll", n=0), record=True)


def enroll_like(text, n):
    """Is this the sentence he was asked to say (loosely: speech-to-text gets names and numbers wrong)?"""
    want = re.sub(r"^(say|now say|last one\. say):\s*", "", ENROLL_LINES[n].lower().split(": ", 1)[-1])
    t = re.sub(r"[^\w\s]", "", text.lower()); w = re.sub(r"[^\w\s]", "", want)
    return fuzz.token_sort_ratio(t, w) >= 60 and len(t.split()) >= len(w.split()) * 0.5


@skill("voice_off", [r"\b(turn off|disable|switch off|stop) voice (id|identification|recognition|check)\b", r"^forget my voice$"], [], group="General", priority=4)
def voice_off(s, text):
    with db() as c:
        c.execute("delete from voiceprints")
    return dict(say="Voice ID is off and your voiceprint is deleted, sir.")


@skill("voice_status", [r"\b(is )?voice (id|identification|recognition)\b.*\b(on|status|working|enabled)\b", r"\bdo you (know|recognise|recognize) my voice\b"], [], group="General", priority=4)
def voice_status(s, text):
    if not enrolled():
        return dict(say="Voice ID is off. Say “learn my voice” to set it up.")
    last = kv_get("voice_last") or {}
    return dict(say=f"Voice ID is on with {len(prints())} samples; I accept a match of {threshold():.2f} or better." +
                (f' Your last command scored {last["score"]:.2f}.' if last.get("score") is not None else ""))


RISKY = {"sms", "restart_app"}   # plus WhatsApp sends (pending kind wa_send)


def risky(p):
    return p and (p["kind"] == "wa_send" or (p["kind"] == "confirm" and p.get("skill") in RISKY))


def voice_ok(p):
    """For a risky confirmation: did the owner's voice give the command and the yes? None = can't tell (typed)."""
    if not enrolled():
        return True
    v = VOICE.get()
    if v is None:
        return None
    cmd = p.get("voice")            # the score of the original command (longer audio, more reliable)
    if cmd is None:
        sc = v["score"]
    else:   # weight by length: "send it" alone is too short to tell voices apart
        w1, w2 = max(0.5, p.get("voice_secs") or 1.0), max(0.3, v["secs"])
        sc = (cmd * w1 + v["score"] * w2) / (w1 + w2)
    log.info("voice check: %.2f (command %s, now %.2f) threshold %.2f", sc, cmd, v["score"], threshold())
    return sc >= threshold()
