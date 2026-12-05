"""Jarvis' offline understanding: no AI. Each skill registers regex patterns (with named slots) and example phrases.
A sentence is normalised, matched against every pattern; if none matches, fuzzy matching against the examples
catches loose wording ("wats my top song"). Adding a command = one @skill function."""
import re
from rapidfuzz import fuzz, process

SKILLS = []
FILLER = r"^(?:(?:hey|ok|okay|hi|yo)\s+)?(?:jarvis[,\s]+)?(?:please\s+|can you\s+|could you\s+|would you\s+|will you\s+|tell me\s+|i want to know\s+|do you know\s+)*"
NUM = {"a": 1, "an": 1, "one": 1, "two": 2, "three": 3, "four": 4, "five": 5, "six": 6, "seven": 7, "eight": 8, "nine": 9, "ten": 10,
       "eleven": 11, "twelve": 12, "fifteen": 15, "twenty": 20, "thirty": 30, "forty": 40, "forty five": 45, "fifty": 50, "sixty": 60, "half an": 0.5, "half a": 0.5}


def normalise(text: str) -> str:
    t = text.lower().strip()
    t = re.sub(r"[“”\"!?.,;:]+", " ", t)
    # WhatsApp in its spoken/typed spellings, before "whats" -> "what is" turns it into "what isapp"
    t = re.sub(r"\bwhat'?s\s?app\b|\bwhatsup\b|\bwhats\s?up(?=\s+(?:message|messages|chat|chats|msg|from|to)\b)", "whatsapp", t)
    t = t.replace("whatsapp", "\x00wa\x00")
    for a, b in (("what's", "what is"), ("whats", "what is"), ("who's", "who is"), ("i'm", "i am"), ("it's", "it is"),
                 ("don't", "do not"), ("isn't", "is not"), ("didn't", "did not"), ("wat ", "what "), ("favorite", "favourite")):
        t = t.replace(a, b)
    t = t.replace("\x00wa\x00", "whatsapp")
    t = re.sub(r"\s+", " ", t).strip()
    t = re.sub(FILLER, "", t).strip()
    t = re.sub(r"\s*\bjarvis$", "", t).strip()
    return t


def skill(name, patterns, examples=(), confirm=None, help=None, group="General", priority=0):
    """confirm: function(slots)->question; when set, the action runs only after the owner says yes."""
    def wrap(fn):
        SKILLS.append(dict(name=name, rx=[re.compile(p) for p in patterns], examples=list(examples), fn=fn,
                           confirm=confirm, help=help, group=group, priority=priority))
        SKILLS.sort(key=lambda s: -s["priority"])
        return fn
    return wrap


def match(text: str):
    """Returns (skill, slots, how) or (None, {}, None)."""
    t = normalise(text)
    if not t:
        return None, {}, None
    for s in SKILLS:
        for rx in s["rx"]:
            m = rx.search(t)
            if m:
                return s, {k: (v or "").strip() for k, v in m.groupdict().items()}, "pattern"
    choices = [(e, s) for s in SKILLS for e in s["examples"]]
    if choices:
        best = process.extractOne(t, [c[0] for c in choices], scorer=fuzz.token_set_ratio)
        if best and best[1] >= 86:
            return choices[best[2]][1], {}, f"fuzzy {best[1]:.0f}"
    return None, {}, None


def catalog():
    """For the help card and for the AI fallback: what Jarvis can do."""
    out = {}
    for s in SKILLS:
        if s["help"]:
            out.setdefault(s["group"], []).append(dict(name=s["name"], help=s["help"], example=(s["examples"] or [""])[0]))
    return out


# ---------- slot helpers ----------
def number(s: str):
    s = (s or "").strip().lower()
    try:
        return float(s)
    except ValueError:
        pass
    if s in NUM:
        return NUM[s]
    parts = s.split()
    if len(parts) == 2 and parts[0] in NUM and parts[1] in NUM:
        return NUM[parts[0]] + NUM[parts[1]]
    return None


def span(t: str) -> tuple:
    """'this week' / 'today' / 'this month' / 'this year' / 'all time' -> (Encore range, words)."""
    t = t or ""
    if re.search(r"\b(today|this week|last week|past week|7 days|seven days|recently)\b", t):
        return "7d", "this week"
    if re.search(r"\b(this year|last year|past year|12 months)\b", t):
        return "365d", "this year"
    if re.search(r"\b(ever|all time|of all time|overall)\b", t):
        return "all", "of all time"
    if re.search(r"\b(3 months|three months|quarter)\b", t):
        return "90d", "in the last 3 months"
    return "30d", "this month"


DEVICE_WORDS = {"ipad": "ipad", "tablet": "ipad", "phone": "phone", "mobile": "phone", "galaxy": "phone", "samsung": "phone",
                "laptop": "laptop", "computer": "laptop", "pc": "laptop", "windows": "laptop", "browser": "laptop"}


def device_kind(s: str):
    for w, k in DEVICE_WORDS.items():
        if re.search(rf"\b{w}\b", s or ""):
            return k
    return None
