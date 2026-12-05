"""Device skills: calendar, alarms, reminders, calls, texts, apps, volume, battery, torch, lock.
They don't touch devices themselves: they return `native` = {action, args, kind} and an `after` formatter. main.py runs the
action on the device you're talking on (through the page bridge) or on another connected app, then calls the formatter."""
import re
from datetime import datetime, timedelta
from .engine import skill, device_kind, number
from .skills import CLIENT, TZ, L, sure

AFTER = {}


def after(name):
    def wrap(fn):
        AFTER[name] = fn
        return fn
    return wrap


DAYS = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"]


def when(text, default_hour=None, am=False):
    """am: no am/pm said means morning (alarms)."""
    """'tomorrow at 7:30 pm' / 'friday at 5' / 'at 18:00' / 'noon' -> datetime (None if no time and no default)."""
    now = datetime.now(TZ)
    day = now.date()
    if re.search(r"\btomorrow\b", text):
        day = day + timedelta(days=1)
    else:
        for i, d in enumerate(DAYS):
            if re.search(rf"\b(on |this |next )?{d}\b", text):
                ahead = (i - now.weekday()) % 7 or 7
                day = day + timedelta(days=ahead)
    m = re.search(r"\b(?:at |for |by )?(\d{1,2})(?:[:.](\d{2}))?\s*(am|pm|a\.m\.|p\.m\.|in the morning|in the evening|at night|tonight)?\b(?!\s*(?:minutes?|hours?|seconds?|days?|%|percent))", text)
    if re.search(r"\bnoon\b", text):
        h, mi = 12, 0
    elif re.search(r"\bmidnight\b", text):
        h, mi = 0, 0
    elif m and (m.group(2) or m.group(3) or re.search(r"\b(?:at|alarm for|wake me(?: up)?(?: at)?) \d", text)):
        h, mi = int(m.group(1)), int(m.group(2) or 0)
        ap = (m.group(3) or "").replace(".", "")
        if ap.startswith("pm") or ap in ("in the evening", "at night", "tonight") or (not ap and not am and h < 7 and h != 0 and "morning" not in text):
            h = h + 12 if h < 12 else h
        if ap.startswith("am") and h == 12:
            h = 0
    elif default_hour is not None:
        h, mi = default_hour, 0
    else:
        return None
    if h > 23 or mi > 59:
        return None
    dt = datetime(day.year, day.month, day.day, h, mi, tzinfo=TZ)
    if dt < now and not re.search(r"\b(today|tomorrow|" + "|".join(DAYS) + r")\b", text):
        dt += timedelta(days=1)
    return dt


def target(text, action):
    """Which device: the one named in the sentence, else the one you're talking on, else a phone/iPad that can do it."""
    kind = device_kind(text)
    c = CLIENT.get()
    if not kind and action in (c.get("caps") or []):
        return None   # this device
    return kind or "any"


def spoken_time(dt):
    return dt.strftime("%-I:%M %p").replace(":00 ", " ")


def spoken_day(dt):
    d = (dt.date() - datetime.now(TZ).date()).days
    return "today" if d == 0 else "tomorrow" if d == 1 else dt.strftime("%A")


# ---------------- calendar ----------------
@skill("calendar", [r"\b(calendar|schedule|agenda|meetings?|appointments?|events?)\b.*\b(today|tomorrow|this week|week|on \w+day)?",
                    r"\bwhat (do i have|is planned|am i doing)\b", r"\b(am i|are we) (free|busy)\b"],
       ["what is on my calendar today", "do i have any meetings tomorrow"], help="Your calendar: “what's on my calendar tomorrow”", group="Phone & devices", priority=-1)
def calendar(s, text):
    if re.search(r"^(add|create|schedule|put|book|new)\b", text):
        return calendar_add(s, text)
    now = datetime.now(TZ)
    start = datetime(now.year, now.month, now.day, tzinfo=TZ)
    label = "today"
    if "tomorrow" in text:
        start, label = start + timedelta(days=1), "tomorrow"
    days = 7 if re.search(r"\bweek\b", text) else 1
    if days == 7:
        label = "this week"
    for i, d in enumerate(DAYS):
        if re.search(rf"\b{d}\b", text):
            start = start + timedelta(days=(i - now.weekday()) % 7)
            label = f"on {d.capitalize()}"
    return dict(native=dict(action="calendar.list", args=dict(start=start.isoformat(), to=(start + timedelta(days=days)).isoformat(),
                                                             **{"from": start.isoformat()}), kind=target(text, "calendar.list")),
                after="calendar", ctx=dict(label=label))


@after("calendar")
def _cal(r, ctx):
    if not r["ok"]:
        return dict(say="I couldn't read your calendar" + (": I need permission." if r.get("error") == "permission" else "."))
    seen, ev = set(), []
    for e in r["data"] or []:            # the same holiday comes from several calendars
        k = ((e.get("title") or "").strip().lower(), (e.get("start") or "")[:10] if e.get("allDay") else e.get("start"))
        if k not in seen:
            seen.add(k); ev.append(e)
    def t(e):
        return "all day" if e.get("allDay") else datetime.fromisoformat(e["start"]).astimezone(TZ).strftime("%-I:%M %p")
    q = ctx.get("q")
    if q:   # "do I have the information theory lecture": only the matching events
        from rapidfuzz import fuzz
        hit = [e for e in ev if max(fuzz.partial_ratio(q.lower(), (e.get("title") or "").lower()),
                                    fuzz.token_set_ratio(q.lower(), (e.get("title") or "").lower())) >= 75]
        if not hit:
            out = dict(say=f'I don\'t see {q} on your calendar {ctx["label"]}' + (f', sir. You have {len(ev)} other event{"s" if len(ev) > 1 else ""}.' if ev else ", sir. It's clear."))
            if ev:
                out["card"] = L(f'Calendar {ctx["label"]}', [dict(title=e["title"], sub=t(e)) for e in ev])
            return out
        def day(e):
            d = datetime.fromisoformat(e["start"]).astimezone(TZ).date()
            today = datetime.now(TZ).date()
            return "today" if d == today else "tomorrow" if d == today + timedelta(days=1) else d.strftime("on %A %-d %B")
        e = hit[0]
        return dict(say=f'Yes, sir: {e["title"]} {day(e)} at {t(e)}' + (f', in {e["location"]}' if e.get("location") else "") + "." +
                    (f" {len(hit) - 1} more match." if len(hit) > 1 else ""),
                    card=L(f"Calendar: {q}", [dict(title=x["title"], sub=f'{day(x)} {t(x)}') for x in hit]))
    if not ev:
        return dict(say=f'Your calendar is clear {ctx["label"]}.')
    first = "; ".join(f'{e["title"]} ' + ("all day" if e.get("allDay") else "at " + t(e)) for e in ev[:3])
    return dict(say=f'You have {len(ev)} {"event" if len(ev) == 1 else "events"} {ctx["label"]}: {first}.',
                card=L(f'Calendar {ctx["label"]}', [dict(title=e["title"], sub=f'{t(e)}{" · " + e["location"] if e.get("location") else ""}') for e in ev]))


@skill("calendar_add", [r"^(?:add|create|schedule|put|book|make)\s+(?:a |an )?(?:meeting|event|appointment|calendar entry)?\s*(?:called |for |about )?(?P<title>.+?)\s+(?:to|in|on) my calendar\b",
                        r"^(?:add|create|schedule|book)\s+(?:a |an )?(?:meeting|event|appointment)\s+(?:called |for |about |with )?(?P<title>.+?)(?:\s+(?:today|tomorrow|on \w+|at \d.*|this \w+))+$"],
       [], help="Add to your calendar: “add dentist tomorrow at 5 pm to my calendar”", group="Phone & devices", priority=1)
def calendar_add(s, text):
    title = re.sub(r"\b(today|tomorrow|on \w+day|at \d{1,2}([:.]\d{2})?\s*(am|pm)?|this \w+|for (one|an|\d+) hours?)\b", "", s.get("title") or text).strip(" ,") or "Event"
    dt = when(text, default_hour=9)
    hours = 1
    m = re.search(r"for (\d+|one|two|an) hours?", text)
    if m:
        hours = number(m.group(1).replace("an", "one")) or 1
    return dict(native=dict(action="calendar.add", args=dict(title=title.capitalize(), start=dt.isoformat(), end=(dt + timedelta(hours=hours)).isoformat()),
                            kind=target(text, "calendar.add")), after="calendar_add", ctx=dict(title=title, dt=dt.isoformat()))


@after("calendar_add")
def _cal_add(r, ctx):
    if not r["ok"]:
        return dict(say="I couldn't add that to your calendar.")
    dt = datetime.fromisoformat(ctx["dt"])
    return dict(say=f'{sure()} {ctx["title"].capitalize()} is on your calendar {spoken_day(dt)} at {spoken_time(dt)}.')


# ---------------- alarms, reminders ----------------
@skill("alarm", [r"\b(?:set |make |create )?(?:an |the |my )?alarm\b", r"\bwake me( up)?\b"], ["set an alarm for 7 am", "wake me up at 6:30"],
       help="Alarms: “wake me up at 6:30”, “alarm for 7 am on my phone”", group="Phone & devices")
def alarm(s, text):
    dt = when(text, am=True)
    if not dt:
        return dict(say="For what time, sir?")
    # days use Android/Apple numbering: 1 = Sunday ... 7 = Saturday
    days = [(i + 1) % 7 + 1 for i, d in enumerate(DAYS) if re.search(rf"\bevery {d}\b", text)]
    if re.search(r"\b(every ?day|daily)\b", text):
        days = list(range(1, 8))
    if re.search(r"\b(week ?days|every weekday)\b", text):
        days = [2, 3, 4, 5, 6]
    return dict(native=dict(action="alarm.set", args=dict(hour=dt.hour, minute=dt.minute, label="Jarvis", days=days), kind=target(text, "alarm.set") if device_kind(text) or "alarm.set" in (CLIENT.get().get("caps") or []) else "phone"),
                after="alarm", ctx=dict(dt=dt.isoformat(), every=bool(days)))


@after("alarm")
def _alarm(r, ctx):
    dt = datetime.fromisoformat(ctx["dt"])
    if not r["ok"]:
        return dict(say="I couldn't set the alarm.")
    return dict(say=f'{sure()} Alarm set for {spoken_time(dt)}{"" if ctx["every"] else " " + spoken_day(dt)}.')


@skill("reminder", [r"^remind me (?:to |about )(?P<t>.+?)(?:\s+(?:at|on|tomorrow|today|tonight)\b.*)?$"], [],
       help="Reminders: “remind me to call mom tomorrow at 6”", group="Phone & devices", priority=1)
def reminder(s, text):
    dt = when(text)
    what = s["t"].strip()
    c = CLIENT.get().get("caps") or []
    if "reminders.add" in c or device_kind(text) == "ipad":
        return dict(native=dict(action="reminders.add", args=dict(title=what.capitalize(), due=dt.isoformat() if dt else None), kind=None if "reminders.add" in c else "ipad"),
                    after="reminder", ctx=dict(t=what, dt=dt.isoformat() if dt else ""))
    if not dt:
        return dict(say="When should I remind you?")
    return dict(native=dict(action="calendar.add", args=dict(title=f"Reminder: {what}", start=dt.isoformat(), end=(dt + timedelta(minutes=15)).isoformat(), alert=0),
                            kind=target(text, "calendar.add")), after="reminder", ctx=dict(t=what, dt=dt.isoformat()))


@after("reminder")
def _rem(r, ctx):
    if not r["ok"]:
        return dict(say="I couldn't save that reminder.")
    when_ = f' {spoken_day(datetime.fromisoformat(ctx["dt"]))} at {spoken_time(datetime.fromisoformat(ctx["dt"]))}' if ctx["dt"] else ""
    return dict(say=f'{sure()} I\'ll remind you to {ctx["t"]}{when_}.')


# ---------------- calls, texts ----------------
@skill("call", [r"^(?:call|ring|dial)\s+(?:my\s+)?(?P<who>.+?)(?:\s+on (?:my )?phone)?$"], [], help="Calls: “call mom”", group="Phone & devices")
def call(s, text):
    who = s["who"]
    if re.fullmatch(r"[\d +()-]{5,}", who):
        return dict(native=dict(action="call", args=dict(number=who.replace(" ", "")), kind=target(text, "call") if "call" in (CLIENT.get().get("caps") or []) else "phone"), after="called", ctx=dict(who=who))
    return dict(native=dict(action="contacts.find", args=dict(name=who), kind=None if "contacts.find" in (CLIENT.get().get("caps") or []) else "phone"),
                after="call_contact", ctx=dict(who=who, kind=None if "call" in (CLIENT.get().get("caps") or []) else "phone"))


@after("call_contact")
def _call_contact(r, ctx):
    if not r["ok"]:
        return dict(say="I couldn't read your contacts, sir." if "permission" not in (r.get("error") or "") else "I need contacts permission on the phone first, sir.")
    cands = wa_candidates(ctx["who"], r["data"] or [])
    if not cands:
        return dict(say=f'I couldn\'t find {ctx["who"]} in your contacts.')
    cands = [c for c in cands if c["score"] >= cands[0]["score"] - 12][:3]      # only the close matches
    # several people match ("Riya"): ask, never dial a guess
    if len(cands) == 1 or (cands[0]["score"] >= 95 and cands[1]["score"] < cands[0]["score"] - 8):
        return call_now(cands[0], ctx["kind"])
    names = ", ".join(f'{k + 1}: {c["name"]}' for k, c in enumerate(cands))
    return dict(say=f"I found {len(cands)}. {names}. Which one should I call, sir?", skill="call",
                card=L("Which one?", [dict(title=c["name"], sub=c["number"]) for c in cands]),
                pending=dict(kind="call_pick", cands=cands, dev=ctx["kind"]))


def call_now(c, kind):
    return dict(say=f'Calling {c["name"]}.', native=dict(action="call", args=dict(number=c["number"]), kind=kind),
                after="called", ctx=dict(who=c["name"]))


@after("called")
def _called(r, ctx):
    return dict(say="" if r["ok"] else "The call didn't go through.")


@skill("sms", [r"^(?:text|message|sms|send a (?:text|message|sms) to)\s+(?:my\s+)?(?P<who>[a-z]+)\s+(?:saying |that |to say )?(?P<msg>.+)$"], [],
       confirm=lambda s: f'Send “{s.get("msg")}” to {s.get("who")}?', help="Texts: “text mom I'm on my way” (asks first)", group="Phone & devices")
def sms(s, text):
    return dict(native=dict(action="contacts.find", args=dict(name=s["who"]), kind=None if "contacts.find" in (CLIENT.get().get("caps") or []) else "phone"),
                after="sms_contact", ctx=dict(who=s["who"], msg=s["msg"], kind=None if "sms.send" in (CLIENT.get().get("caps") or []) else "phone"))


@after("sms_contact")
def _sms_contact(r, ctx):
    if not r["ok"] or not r["data"] or not r["data"][0].get("phones"):
        return dict(say=f'I couldn\'t find {ctx["who"]} in your contacts.')
    c = r["data"][0]
    return dict(native=dict(action="sms.send", args=dict(number=c["phones"][0], text=ctx["msg"]), kind=ctx["kind"]), after="sms_sent", ctx=dict(who=c["name"]))


@after("sms_sent")
def _sms_sent(r, ctx):
    return dict(say=f'{sure()} Message sent to {ctx["who"]}.' if r["ok"] else "The message didn't send.")


# ---------------- WhatsApp (through the phone's notifications: read, reply in place, or open a new chat) ----------------
WA = r"(?:whats\s?app|whatsup|what'?s\s?app)"     # not "what's up": that's a greeting


def _wa_caps():
    return "whatsapp.read" in (CLIENT.get().get("caps") or [])


@skill("whatsapp_read", [rf"^(?:read|check|show|any|tell me|what are|what's|whats|do i have)?\s*(?:my\s+|any\s+|new\s+|the\s+|latest\s+|unread\s+)*{WA}\s*(?:messages?|texts?|chats?|msgs?)?(?:\s+(?:from|by|of)\s+(?P<who>.+?))?\s*\??$",
                         rf"^(?:did|has)\s+(?P<who>.+?)\s+(?:message|text|write|reply)(?:d)?\s+(?:me\s+)?(?:on\s+)?{WA}\s*\??$"], [],
       help="WhatsApp: “read my WhatsApp messages”, “any WhatsApp from Rahul?”", group="Phone & devices")
def whatsapp_read(s, text):
    who = (s.get("who") or "").strip()
    return dict(native=dict(action="whatsapp.read", args=dict(chat=who, limit=8), kind=None if _wa_caps() else "phone"),
                after="wa_read", ctx=dict(who=who))


@after("wa_read")
def _wa_read(r, ctx):
    if not r["ok"]:
        if "access" in (r.get("error") or ""):
            return dict(say="I need notification access to read WhatsApp, sir. I've opened the setting on your phone: switch Jarvis on there.")
        return dict(say="I couldn't read WhatsApp just now, sir.")
    msgs = r["data"] or []
    if not msgs:
        return dict(say=f'Nothing new on WhatsApp{" from " + ctx["who"] if ctx["who"] else ""}, sir.')
    by = {}
    for m in msgs:
        by.setdefault(m["chat"], []).append(m)
    parts = []
    for chat, ms in list(by.items())[:4]:
        last = ms[-3:]
        lines = "; ".join((f'{m["sender"]}: ' if m["sender"] != chat else "") + m["text"] for m in last)
        parts.append(f"{chat} says {lines}" if len(last) == 1 and last[0]["sender"] == chat else f"In {chat}: {lines}")
    more = f" And {len(by) - 4} more chats." if len(by) > 4 else ""
    return dict(say=" ".join(p.rstrip(".") + "." for p in parts) + more,
                card=L("WhatsApp", [dict(title=m["chat"], sub=(m["sender"] + ": " if m["sender"] != m["chat"] else "") + m["text"]) for m in msgs[-8:]]))


@skill("whatsapp_send", [rf"^(?:send\s+(?:a\s+)?{WA}(?:\s+message)?\s+to|{WA}|reply\s+(?:on\s+{WA}\s+)?to)\s+(?P<who>[a-z][a-z .'-]*?)\s+(?:on\s+{WA}\s+)?(?:saying|that|to say|:)\s*(?P<msg>.+)$",
                         rf"^(?:send|tell)\s+(?P<who>[a-z][a-z .'-]*?)\s+(?:on|a|via)\s+{WA}(?:\s+message)?\s+(?:saying|that|:)?\s*(?P<msg>.+)$"], [],
       help="WhatsApp: “WhatsApp Rahul saying I'm on my way” (finds the contact, asks which one if several, confirms by voice, then sends)", group="Phone & devices")
def whatsapp_send(s, text):
    # every contact with a number: the spoken name is matched fuzzily here ("rahool", "mom" -> "Mom ❤️")
    kind = None if _wa_caps() else "phone"
    return dict(native=dict(action="contacts.find", args=dict(name="*"), kind=kind),
                after="wa_pick", ctx=dict(who=s["who"].strip(), msg=s["msg"].strip(), kind=kind))


def _wa_clean(n):
    return re.sub(r"[^\w ]", "", n.lower()).strip()


def wa_candidates(who, contacts):
    from rapidfuzz import fuzz
    names = [c["name"] for c in contacts if c.get("phones")]
    if not names:
        return []
    w = _wa_clean(who)
    scored = {}
    for k, n in enumerate(names):
        cn = _wa_clean(n)
        sc = max(fuzz.WRatio(w, cn), 100 if cn == w else 0, 95 if cn.split(" ")[:1] == w.split(" ")[:1] and w else 0)
        if sc >= 72:
            scored[n] = max(sc, scored.get(n, 0))
    exact = [n for n in names if _wa_clean(n) == w]
    if len(exact) == 1:                       # the full name as saved: no question
        return [dict(name=exact[0], number=next(c for c in contacts if c["name"] == exact[0])["phones"][0], score=100)]
    best = sorted(scored.items(), key=lambda x: -x[1])[:6]
    best = [b for b in best if b[1] >= best[0][1] - 15] if best else best      # "rahul": the Rahuls, not Raj
    by = {c["name"]: c for c in contacts}
    return [dict(name=n, number=by[n]["phones"][0], score=round(sc)) for n, sc in best]


def wa_choose(t, cands):
    """'two' / 'the second' / '2' / 'number 2' / 'rahul kumar' -> that candidate."""
    from rapidfuzz import fuzz
    words = {"one": 1, "won": 1, "van": 1, "first": 1, "two": 2, "to": 2, "too": 2, "second": 2, "three": 3, "tree": 3, "third": 3,
             "four": 4, "for": 4, "fourth": 4, "five": 5, "fifth": 5, "six": 6, "sixth": 6, "last": len(cands)}
    for w in re.findall(r"[a-z0-9]+", t):
        n = int(w) if w.isdigit() else words.get(w)
        if n and 1 <= n <= len(cands) and len(t.split()) <= 4:
            return cands[n - 1]
    best = max(cands, key=lambda c: fuzz.WRatio(_wa_clean(t), _wa_clean(c["name"])))
    return best if fuzz.WRatio(_wa_clean(t), _wa_clean(best["name"])) >= 75 else None


def wa_confirm(c, msg, kind):
    return dict(say=f'Sending “{msg}” to {c["name"]} on WhatsApp. Shall I send it?', skill="whatsapp_send",
                pending=dict(kind="wa_send", name=c["name"], number=c["number"], msg=msg, dev=kind))


@after("wa_pick")
def _wa_pick(r, ctx):
    if not r["ok"]:
        return dict(say="I couldn't read your contacts, sir." if "permission" not in (r.get("error") or "") else "I need contacts permission on the phone first, sir.")
    cands = wa_candidates(ctx["who"], r["data"] or [])
    if not cands:
        return dict(say=f'I couldn\'t find anyone like {ctx["who"]} in your contacts, sir.')
    if len(cands) == 1 or (cands[0]["score"] >= 95 and cands[1]["score"] < cands[0]["score"] - 8):
        return wa_confirm(cands[0], ctx["msg"], ctx["kind"])
    names = ", ".join(f'{k + 1}: {c["name"]}' for k, c in enumerate(cands))
    return dict(say=f"I found {len(cands)}. {names}. Which one, sir?", skill="whatsapp_send",
                card=L("Which one?", [dict(title=c["name"], sub=c["number"]) for c in cands]),
                pending=dict(kind="wa_pick", cands=cands, msg=ctx["msg"], dev=ctx["kind"]))


@after("wa_sent")
def _wa_sent(r, ctx):
    if r["ok"]:
        d = r["data"] or {}
        who = d.get("chat") or ctx["who"]
        if d.get("via") == "opened":
            return dict(say=f"I've opened WhatsApp with the message for {who}, sir. Tap send. To send by itself next time, turn on Jarvis WhatsApp sending in Accessibility.")
        return dict(say=f"{sure()} Sent to {who} on WhatsApp.")
    e = r.get("error") or ""
    if e == "locked":
        return dict(say=f'{ctx["who"]} has no recent WhatsApp chat I can reply in, and the phone is locked. Unlock it and say send it again, sir.')
    if "access" in e:
        return dict(say="I need notification access for WhatsApp, sir. I've opened the setting on your phone.")
    return dict(say="The WhatsApp message didn't go through, sir.")


# ---------------- apps, volume, battery, torch, lock ----------------
@skill("open_app", [r"^(?:open|launch|start|run)\s+(?:the |my )?(?P<app>[a-z0-9 .+-]+?)(?:\s+app)?(?:\s+on (?:my |the )?(?P<dev>phone|laptop|computer|pc))?$"], [],
       help="Open an app: “open Spotify”, “open Chrome on my laptop”", group="Phone & devices", priority=-1)
def open_app(s, text):
    return dict(native=dict(action="app.open", args=dict(name=s["app"]), kind=target(text, "app.open") if not s.get("dev") else device_kind(s["dev"])), after="opened", ctx=dict(app=s["app"]))


@after("opened")
def _opened(r, ctx):
    return dict(say=f'Opening {(r.get("data") or {}).get("opened") or ctx["app"]}.' if r["ok"] else f'I couldn\'t find an app called {ctx["app"]}.')


@skill("volume", [r"\b(?:volume|sound)\b.*\b(?P<dir>up|down|louder|quieter|lower|higher|max|maximum|mute|off)\b", r"^(?P<dir>louder|quieter|mute|unmute)\b",
                  r"\b(?:set |turn )?(?:the )?volume (?:to )?(?P<lvl>\d{1,3})\b"], ["turn the volume up"], help="Volume: “volume up”, “volume to 40 on my laptop”", group="Phone & devices")
def volume(s, text):
    if s.get("lvl"):
        return dict(native=dict(action="volume.set", args=dict(level=min(100, int(s["lvl"]))), kind=target(text, "volume.set")), after="vol", ctx=dict(lvl=s["lvl"]))
    d = s.get("dir", "")
    if d in ("max", "maximum"):
        return dict(native=dict(action="volume.set", args=dict(level=100), kind=target(text, "volume.set")), after="vol", ctx=dict(lvl=100))
    if d in ("mute", "off"):
        return dict(native=dict(action="volume.set", args=dict(level=0), kind=target(text, "volume.set")), after="vol", ctx=dict(lvl=0))
    delta = 15 if d in ("up", "louder", "higher", "unmute") else -15
    return dict(native=dict(action="volume.change", args=dict(delta=delta), kind=target(text, "volume.change")), after="vol", ctx=dict())


@after("vol")
def _vol(r, ctx):
    if not r["ok"]:
        return dict(say="I can't change the volume there.")
    lvl = ctx.get("lvl", (r.get("data") or {}).get("level"))
    return dict(say=f"Volume {lvl} percent." if lvl is not None else "Done.")


@skill("battery", [r"\bbattery\b", r"\bhow much charge\b"], ["what is my battery level"], help="Battery: “phone battery”", group="Phone & devices")
def battery(s, text):
    kind = device_kind(text)
    return dict(native=dict(action="battery", args={}, kind=kind if kind else (None if "battery" in (CLIENT.get().get("caps") or []) else "phone")), after="battery",
                ctx=dict(dev=kind or CLIENT.get().get("kind") or "device"))


@after("battery")
def _bat(r, ctx):
    if not r["ok"] or not r.get("data"):
        return dict(say="I couldn't read the battery.")
    d = r["data"]
    return dict(say=f'Your {ctx["dev"]} is at {round(d["level"])} percent{", charging" if d.get("charging") else ""}.')


@skill("flashlight", [r"\b(?:turn |switch )?(?P<on>on|off)\b.*\b(?:flash ?light|torch)\b", r"\b(?:flash ?light|torch)\b.*\b(?P<on2>on|off)\b"], [],
       help="Torch: “turn on the flashlight”", group="Phone & devices")
def flashlight(s, text):
    on = (s.get("on") or s.get("on2")) == "on"
    return dict(native=dict(action="flashlight", args=dict(on=on), kind=None if "flashlight" in (CLIENT.get().get("caps") or []) else "phone"), after="ok", ctx=dict(say="Torch on." if on else "Torch off."))


@skill("lock", [r"^lock (?:my |the )?(?:laptop|computer|pc|screen|windows)$"], [], help="“lock my laptop”", group="Phone & devices")
def lock(s, text):
    return dict(native=dict(action="lock", args={}, kind="laptop" if "lock" not in (CLIENT.get().get("caps") or []) else None), after="ok", ctx=dict(say="Locked."))


@after("ok")
def _ok(r, ctx):
    return dict(say=ctx.get("say", "Done.") if r["ok"] else "That didn't work there.")


@after("music")
def _music(r, ctx):
    return dict(say=f'{sure()} Playing {ctx["label"]} on your {ctx["kind"]}.' if r["ok"] else f'I couldn\'t start Encore on your {ctx["kind"]}.')


@after("timer")
def _timer(r, ctx):
    return dict(say=ctx["say"] if r["ok"] else "I couldn't set the timer there.")
