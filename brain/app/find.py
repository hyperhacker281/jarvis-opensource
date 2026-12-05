"""One "find" command that searches where the words point: lecture/meeting/exam -> calendar, song -> music,
video/movie -> videos, note -> notes. Unclear: music, then videos, then notes; nothing found -> the AI (web search)."""
import re
from datetime import datetime, timedelta
from rapidfuzz import fuzz
from .engine import skill
from . import phone, skills
from .skills import TZ, L

CAL = r"\b(lectures?|class(?:es)?|meetings?|exams?|tests?|quiz(?:zes)?|appointments?|events?|labs?|seminars?|tutorials?|deadlines?|interviews?|presentations?|viva|practicals?|sessions?|workshops?|birthdays?|party|dinner|lunch|flights?|trips?|schedule|calendar|agenda|plans?)\b"
WHEN = r"\b(today|tonight|tomorrow|this week|next week|this weekend|monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b"
VID = r"\b(videos?|movies?|films?|episodes?|series|shows?)\b"
SONG = r"\b(songs?|music|tracks?|albums?|singers?|artists?)\b"
NOTE = r"\b(notes?|remembered|remember)\b"
FILL = r"\b(the|a|an|any|my|some|for|in|on|of|at|scheduled|planned|there|got|called|named|about)\b"


def topic(q):
    t = re.sub("|".join((CAL, WHEN, VID, SONG, NOTE, FILL)), " ", q)
    return re.sub(r"\s+", " ", t).strip(" ?.!,")


@skill("find", [r"^(?:can you |could you |please |jarvis )*(?:search|look|find|look up)(?: for| up)?(?: me)? (?P<q>.+)$",
                r"^(?:can you |could you |please )*check (?:if|whether) (?:i have )?(?P<q>.+)$",
                r"^(?:do|did) i have (?P<q>.+)$", r"^is there (?P<q>(?:a|an|any) .+)$", r"^have i got (?P<q>.+)$"],
       ["do i have the information theory lecture today", "search for kesariya"],
       help="Find anything: “do I have the maths lecture tomorrow”, “search for Kesariya”, “find my note about wifi”", group="General", priority=1)
def find(s, text):
    q = s.get("q", "").strip(" ?.!")
    if re.search(r"\bvault\b|\bpasswords?\b|\bapi keys?\b", q):
        return dict(say="", card=dict(type="vault", q=re.sub(r"\b(in|inside) (my |the )?vault\b|\bmy\b", "", q).strip()))
    if re.search(r"\b(timers?|alarms?)\b", q):
        return dict(miss=True, say="")
    t = topic(q)
    if re.search(CAL, q) or (re.search(WHEN, q) and not re.search(SONG + "|" + VID, q)):
        return calendar(t, text)
    if re.search(VID, q):
        return skills.find_music(dict(q=t or q, k="video"), text)
    if re.search(SONG, q):
        return skills.find_music(dict(q=t or q, k="song"), text)
    if re.search(NOTE, q):
        return notes(t) or dict(say=f"No note about {t}.")
    # unclear: everything local, strictest first; then let the AI search the web
    r = skills.encore.sub("search3", query=t, songCount=10, artistCount=0, albumCount=0).get("searchResult3", {}).get("song", []) if t else []
    r = [x for x in r if fuzz.partial_ratio(t.lower(), x["title"].lower()) >= 85] or skills.fuzzy_songs(t, limit=10, floor=84)
    if r:
        return skills.find_music(dict(q=t, k="song"), text)
    if t and skills.find_video(t):
        return skills.find_music(dict(q=t, k="video"), text)
    n = notes(t)
    if n:
        return n
    return dict(miss=True, say=f"I couldn't find {t or q} in your music, videos or notes.")


def notes(t):
    if not t:
        return None
    rows = skills.db().execute("select * from notes order by id desc limit 300").fetchall()
    hits = [r for r in rows if fuzz.partial_ratio(t.lower(), r["text"].lower()) >= 80]
    if not hits:
        return None
    return dict(say=f"Found {len(hits)} note{'s' if len(hits) > 1 else ''}: {hits[0]['text']}.", card=L("Notes", [dict(title=r["text"]) for r in hits[:10]]))


def calendar(t, text):
    if re.search(WHEN, text):
        out = phone.calendar({}, text)
    else:   # no day said: look two weeks ahead
        now = datetime.now(TZ)
        start = datetime(now.year, now.month, now.day, tzinfo=TZ)
        out = dict(native=dict(action="calendar.list", args={"from": start.isoformat(), "to": (start + timedelta(days=14)).isoformat()},
                               kind=phone.target(text, "calendar.list")), after="calendar", ctx=dict(label="in the next two weeks"))
    out["ctx"] = dict(out.get("ctx", {}), q=t)
    return out
