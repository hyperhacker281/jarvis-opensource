"""Owner's other apps by voice: MayorShield (threats and flags) and Resume Matcher (job applications)."""
import os, re, time
from datetime import datetime, timedelta, timezone
import httpx
from .engine import skill

SHIELD = os.environ.get("SHIELD_URL", "http://shield:8100")
SHIELD_EMAIL = os.environ.get("SHIELD_EMAIL", "")
SHIELD_PASSWORD = os.environ.get("SHIELD_PASSWORD", "")
SHIELD_MUNI = int(os.environ.get("SHIELD_MUNICIPALITY", "1"))
RESUME = os.environ.get("RESUME_URL", "http://resume-matcher:8000")
T = httpx.Timeout(15.0, connect=5.0)
_tok = {"v": None, "at": 0.0}

CATEGORY = {"threat": "threat", "harassment": "harassment", "private_info": "private information",
            "false_or_repeated_claim": "false claim", "hate": "hate speech", "rude_political": "rude political",
            "criticism": "criticism", "coordinated": "coordinated activity", "spam": "spam"}


def _period(text: str):
    """(start, label) from words like today / yesterday / this week / this month."""
    now = datetime.now(timezone.utc)
    if re.search(r"\btoday\b", text):
        return now.replace(hour=0, minute=0, second=0, microsecond=0), "today"
    if re.search(r"\byesterday\b", text):
        return now.replace(hour=0, minute=0, second=0, microsecond=0) - timedelta(days=1), "since yesterday"
    if re.search(r"\b(this|last|past) month\b", text):
        return now - timedelta(days=30), "in the last 30 days"
    if re.search(r"\b(this|last|past) week\b|\bthis week\b", text):
        return now - timedelta(days=7), "in the last 7 days"
    return None, ""


def _when(s):
    try:
        d = datetime.fromisoformat(str(s).replace("Z", "+00:00"))
        return d if d.tzinfo else d.replace(tzinfo=timezone.utc)
    except (TypeError, ValueError):
        return None


def _shield(path: str, **params):
    if not SHIELD_PASSWORD:
        raise RuntimeError("MayorShield sign-in is not set up for me yet")
    if not _tok["v"] or time.time() - _tok["at"] > 3000:
        r = httpx.post(f"{SHIELD}/api/auth/login", json={"email": SHIELD_EMAIL, "password": SHIELD_PASSWORD,
                                                         "portal": "admin"}, timeout=T)
        r.raise_for_status()
        d = r.json()
        _tok.update(v=d.get("access_token") or d.get("token"), at=time.time())
    r = httpx.get(f"{SHIELD}/api{path}", params={"municipality_id": SHIELD_MUNI, **params},
                  headers={"Authorization": f"Bearer {_tok['v']}"}, timeout=T)
    if r.status_code == 401:
        _tok["v"] = None
    r.raise_for_status()
    return r.json()


@skill("shield_status",
       [r"\b(?:mayor ?shield|shield)\b",
        r"\b(?:any |new |open |latest )?(?:threats?|flags?|flagged (?:posts?|comments?)|harassment)\b"
        r".*\b(?:today|yesterday|this week|this month|for (?:petra|the mayor)|in libcice|libčice)\b"],
       ["any new threats in mayorshield today", "how is mayorshield", "open flags in mayor shield this week"],
       help="MayorShield: “any new threats in MayorShield today?”, “open flags this week”", group="Apps", priority=2)
def shield_status(s, text):
    try:
        flags = _shield("/flags", status="open", limit=200)
    except Exception as exc:  # noqa: BLE001
        return dict(say=f"I couldn't reach MayorShield: {exc}.")
    flags = (flags.get("items") or []) if isinstance(flags, dict) else flags
    start, label = _period(text)
    recent = [f for f in flags if start and (_when(f.get("created_at")) or start) >= start] if start else flags
    urgent = [f for f in recent if f.get("urgent") or f.get("tier") == "red"]
    if not recent:
        return dict(say=f"No new flags in MayorShield {label}. {len(flags)} still open overall." if start
                    else "MayorShield has no open flags right now.")
    kinds = {}
    for f in recent:
        k = CATEGORY.get(f.get("category") or "", (f.get("flag_type") or "other").replace("_", " "))
        kinds[k] = kinds.get(k, 0) + 1
    parts = ", ".join(f"{n} {k}" for k, n in sorted(kinds.items(), key=lambda x: -x[1])[:4])
    head = f"{len(recent)} open flag{'s' if len(recent) != 1 else ''} in MayorShield{' ' + label if label else ''}: {parts}."
    if urgent:
        top = urgent[0]
        head += f" {len(urgent)} urgent. The most serious: {(top.get('reason') or '').split('.')[0][:160]}."
    else:
        head += " Nothing urgent."
    return dict(say=head)


def _applications():
    r = httpx.get(f"{RESUME}/api/v1/applications", timeout=T)
    r.raise_for_status()
    return [a for col in (r.json().get("columns") or {}).values() for a in col]


def _company(a):
    if a.get("company"):
        return a["company"]
    role = a.get("role") or ""
    return role.split("@", 1)[1].strip() if "@" in role else role.strip(" -") or "an unnamed job"


@skill("job_applications",
       [r"\b(?:which|what|how many) (?:jobs?|companies|positions|roles)\b.*\bappl(?:y|ied)\b",
        r"\bmy (?:job )?applications?\b", r"\bjob (?:applications?|tracker)\b",
        r"\b(?:did|have) i appl(?:y|ied)\b.*\b(?:today|yesterday|this week|this month|anywhere|to)\b"],
       ["which jobs did i apply to this week", "how many jobs have i applied to", "my job applications"],
       help="Job applications: “which jobs did I apply to this week?”, “how many applications do I have?”",
       group="Apps", priority=2)
def job_applications(s, text):
    try:
        apps = _applications()
    except Exception as exc:  # noqa: BLE001
        return dict(say=f"I couldn't reach the resume app: {exc}.")
    m = re.search(r"\bappl(?:y|ied) (?:to|at|for) (?P<c>[a-z0-9 .&-]+?)\??$", text)
    if m and not _period(text)[0] and m.group("c").strip() not in ("any", "anything", "anywhere", "jobs"):
        c = m.group("c").strip()
        hit = [a for a in apps if c in (_company(a) + " " + (a.get("role") or "")).lower()]
        if not hit:
            return dict(say=f"No, I don't see an application to {c}.")
        a = hit[0]
        d = _when(a.get("applied_at") or a.get("created_at"))
        return dict(say=f"Yes, {(a.get('role') or _company(a)).replace(' @ ', ' at ')}, status {a.get('status')}"
                        + (f", applied on {d:%d %B}." if d else "."))
    start, label = _period(text)
    if start:
        apps = [a for a in apps if (_when(a.get("applied_at") or a.get("created_at")) or start) >= start
                and (a.get("applied_at") or a.get("created_at"))]
    if not apps:
        return dict(say=f"No job applications {label or 'in the tracker yet'}.")
    apps.sort(key=lambda a: a.get("applied_at") or a.get("created_at") or "", reverse=True)
    by = {}
    for a in apps:
        by[a.get("status") or "saved"] = by.get(a.get("status") or "saved", 0) + 1
    names = ", ".join(_company(a) for a in apps[:6])
    more = f" and {len(apps) - 6} more" if len(apps) > 6 else ""
    status = ", ".join(f"{n} {k}" for k, n in by.items())
    return dict(say=f"{len(apps)} application{'s' if len(apps) != 1 else ''}{' ' + label if label else ''}: "
                    f"{names}{more}. Status: {status}.")
