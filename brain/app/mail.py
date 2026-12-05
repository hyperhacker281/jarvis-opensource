"""Mail via an operator-configured n8n workflow. Sending requires confirmation."""
import base64, json, logging, os, re, time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
from email.message import EmailMessage
from email.utils import getaddresses, parsedate_to_datetime
import httpx
from rapidfuzz import fuzz
from .engine import skill
from .skills import TZ, db, L
from . import llm

log = logging.getLogger("jarvis.mail")
GMAIL = ("gmail1", "gmail2")
SMTP_FROM = os.environ.get("JARVIS_SMTP_FROM", "")
SMTP_SENDER = os.environ.get("JARVIS_SMTP_SENDER", "")
SIGNATURE = os.environ.get("JARVIS_MAIL_SIGNATURE", "").strip()
NOREPLY = re.compile(r"(?i)(no-?reply|do-?not-?reply|notifications?@|mailer-daemon|bounce|newsletter|news@|info@|support@|alerts?@|updates?@)")


def tables():
    with db() as c:
        c.execute("create table if not exists mail_contacts (email text primary key, name text, names text, sent integer default 0, "
                  "recv integer default 0, last real, accounts text, subjects text)")
        c.execute("create table if not exists mail_seen (id text primary key)")


tables()


def _kv(k, default=None):
    row = db().execute("select v from kv where k = ?", (k,)).fetchone()
    return json.loads(row[0]) if row else default


def _kv_set(k, v):
    with db() as c:
        c.execute("insert or replace into kv (k, v) values (?, ?)", (k, json.dumps(v)))


def configured():
    return bool((_kv("mail") or {}).get("token"))


def call(route, path=None, timeout=30, **body):
    cfg = _kv("mail") or {}
    if not cfg.get("token"):
        raise RuntimeError("email isn't connected yet")
    r = httpx.post(cfg["url"], headers={"x-jarvis-token": cfg["token"]}, json=dict(route=route, path=path, **body), timeout=timeout)
    if r.status_code == 403:
        raise RuntimeError("the mail workflow refused the request")
    r.raise_for_status()
    d = r.json()
    if isinstance(d, dict) and d.get("error") and not d.get("id") and not d.get("messages"):
        raise RuntimeError(str(d.get("error"))[:200])
    return d


def accounts():
    """{route: address} of the two Gmail accounts (cached)."""
    acc = _kv("mail_accounts") or {}
    if len(acc) < 2:
        for a in GMAIL:
            try:
                acc[a] = call(f"{a}-get", "profile").get("emailAddress", "")
            except Exception as e:
                log.warning("profile %s: %s", a, e)
        if all(acc.get(a) for a in GMAIL):
            _kv_set("mail_accounts", acc)
    return acc


# ---------------- reading ----------------
def _hdr(m, name):
    for h in (m.get("payload") or {}).get("headers") or []:
        if h.get("name", "").lower() == name.lower():
            return h.get("value", "")
    return ""


def _meta(acc, mid):
    return call(f"{acc}-get", f"messages/{mid}?format=metadata&metadataHeaders=From&metadataHeaders=To&metadataHeaders=Cc"
                              f"&metadataHeaders=Subject&metadataHeaders=Date")


def search(q, limit=8, accs=GMAIL):
    """Newest messages matching a Gmail query in both accounts: [{acc, id, from, subject, date, snippet, unread}]."""
    out = []
    for acc in accs:
        try:
            ids = [m["id"] for m in (call(f"{acc}-get", f"messages?maxResults={limit}&q={httpx.QueryParams({'q': q})['q']}").get("messages") or [])]
        except Exception as e:
            log.warning("search %s: %s", acc, e)
            continue
        with ThreadPoolExecutor(6) as ex:
            for m in ex.map(lambda i: _safe(_meta, acc, i), ids):
                if not m:
                    continue
                try:
                    at = parsedate_to_datetime(_hdr(m, "Date")).timestamp()
                except Exception:
                    at = int(m.get("internalDate", 0)) / 1000
                out.append(dict(acc=acc, id=m["id"], frm=_hdr(m, "From"), subject=_hdr(m, "Subject") or "(no subject)",
                                at=at, snippet=m.get("snippet", ""), unread="UNREAD" in (m.get("labelIds") or [])))
    out.sort(key=lambda x: -x["at"])
    return out[:limit]


def _safe(fn, *a):
    try:
        return fn(*a)
    except Exception:
        return None


def _who(frm):
    name, addr = (getaddresses([frm]) or [("", frm)])[0]
    return name or addr


# ---------------- contact directory ----------------
def _add(c, addr, name, acc, subject, at, sent):
    addr = addr.strip().lower()
    if not addr or "@" not in addr:
        return
    row = c.execute("select * from mail_contacts where email = ?", (addr,)).fetchone()
    names = set(json.loads(row["names"])) if row else set()
    if name and name.strip().strip('"') and name.strip().lower() != addr:
        names.add(name.strip().strip('"'))
    subs = json.loads(row["subjects"]) if row else []
    if subject and subject not in subs:
        subs = (subs + [subject])[-6:]
    accs = set((row["accounts"] or "").split(",")) - {""} if row else set()
    accs.add(acc)
    c.execute("insert or replace into mail_contacts (email, name, names, sent, recv, last, accounts, subjects) values (?,?,?,?,?,?,?,?)",
              (addr, (sorted(names, key=len)[-1] if names else (row["name"] if row else "")), json.dumps(sorted(names)),
               (row["sent"] if row else 0) + (1 if sent else 0), (row["recv"] if row else 0) + (0 if sent else 1),
               max(at, row["last"] or 0) if row else at, ",".join(sorted(accs)), json.dumps(subs)))


def sync(full=False):
    """Learn contacts from mail headers. Full: last ~400 sent + 300 received per account; else the last 2 days."""
    me = {a.lower() for a in accounts().values() if a}
    queries = [("in:sent", 400, True), ("-in:sent -category:promotions -category:social -category:forums", 300, False)] if full else \
              [("in:sent newer_than:2d", 100, True), ("-in:sent newer_than:2d -category:promotions", 100, False)]
    n = 0
    for acc in GMAIL:
        for q, limit, sent in queries:
            ids, token = [], ""
            while len(ids) < limit:
                path = f"messages?maxResults={min(100, limit - len(ids))}&q={httpx.QueryParams({'q': q})['q']}" + (f"&pageToken={token}" if token else "")
                d = _safe(call, f"{acc}-get", path) or {}
                ids += [m["id"] for m in d.get("messages") or []]
                token = d.get("nextPageToken")
                if not token:
                    break
            seen = {r["id"] for r in db().execute("select id from mail_seen")}
            ids = [i for i in ids if f"{acc}:{i}" not in seen]
            with ThreadPoolExecutor(6) as ex:
                metas = [m for m in ex.map(lambda i: _safe(_meta, acc, i), ids) if m]
            with db() as c:
                for m in metas:
                    try:
                        at = parsedate_to_datetime(_hdr(m, "Date")).timestamp()
                    except Exception:
                        at = int(m.get("internalDate", 0)) / 1000
                    subj = _hdr(m, "Subject")[:120]
                    people = getaddresses([_hdr(m, "To"), _hdr(m, "Cc")]) if sent else getaddresses([_hdr(m, "From")])
                    for name, addr in people:
                        if addr.lower() not in me:
                            _add(c, addr, name, acc, subj, at, sent)
                    c.execute("insert or ignore into mail_seen (id) values (?)", (f"{acc}:{m['id']}",))
                    n += 1
    _kv_set("mail_sync", time.time())
    log.info("mail contacts: %d messages read (%s)", n, "full" if full else "recent")
    return n


def daily():
    """From the background loop: first a full sync, then the last 2 days once a day."""
    if not configured():
        return
    last = _kv("mail_sync") or 0
    if not last:
        sync(full=True)
    elif time.time() - last > 86400:
        sync(full=False)


ORG_WORDS = re.compile(r"\b(?:from|at|of|in|with)\s+(?:the\s+)?(?P<org>[a-z0-9][\w .&-]{1,40}?)(?:\s+(?:university|college|uni|company|office|school|team))?$")


def find(who, context=""):
    """Candidates for a spoken name, best first: [(score, row)]. Context words (organisation, 'university', subjects)
    are matched against the email domain, names and recent subjects."""
    who = who.lower().strip()
    ctx = (context or "").lower()
    m = ORG_WORDS.search(who)
    if m:
        ctx += " " + m.group("org")
        who = who[:m.start()].strip()
    words = [w for w in re.findall(r"[a-z0-9]+", ctx) if len(w) > 2 and w not in ("from", "the", "university", "college", "company", "work", "office")]
    out = []
    for r in db().execute("select * from mail_contacts"):
        if NOREPLY.search(r["email"]):
            continue
        names = json.loads(r["names"] or "[]")
        local = r["email"].split("@")[0].replace(".", " ").replace("_", " ")
        s = max([fuzz.WRatio(who, n.lower()) for n in names] + [fuzz.WRatio(who, local), fuzz.partial_ratio(who, local) - 5])
        if s < 70:
            continue
        hay = (r["email"] + " " + " ".join(names) + " " + " ".join(json.loads(r["subjects"] or "[]"))).lower()
        bonus = sum(15 for w in words if w in hay)
        s += bonus + min(10, (r["sent"] or 0) * 2) + min(4, r["recv"] or 0)
        out.append((s, dict(r), bonus))
    out.sort(key=lambda x: -x[0])
    return out[:6], bool(words)


def pick(who, context=""):
    """One contact, several to choose from, or none."""
    cands, has_ctx = find(who, context)
    if not cands:
        return None, []
    if has_ctx and cands[0][2] > 0 and (len(cands) == 1 or cands[1][2] == 0):
        return cands[0][1], []
    if len(cands) == 1 or cands[0][0] - cands[1][0] >= 18:
        return cands[0][1], []
    return None, [c[1] for c in cands[:4]]


def label(r):
    dom = r["email"].split("@")[1]
    return f'{r["name"] or r["email"].split("@")[0]} ({r["email"]})' + ("" if dom in ("gmail.com", "outlook.com", "yahoo.com", "hotmail.com") else "")


# ---------------- writing / sending ----------------
def compose(instruction, to_name):
    """Subject + short body from the owner's words (his meaning kept; first person)."""
    out = llm.race([{"role": "system", "content": "Write a short, natural email in the operator's spoken instruction. "
                                                  "Use first person, preserve the original facts and meaning, and leave the signature out. "
                                                  'Reply ONLY with JSON: {"subject":"...","body":"..."}'},
                    {"role": "user", "content": f"To: {to_name}\nWhat he said: {instruction}"}],
                   timeout=8, max_tokens=500, temperature=0.3,
                   ok=lambda o: bool(llm._json(o).get("body")))
    d = llm._json(out) if out else {}
    subject = (d.get("subject") or instruction[:60]).strip()
    body = (d.get("body") or f"Hi {to_name.split()[0]},\n\n{instruction}").strip()
    return subject, f"{body}\n\n{SIGNATURE}" if SIGNATURE else body


def send(acc, to, subject, body):
    if acc == "smtp":
        if not SMTP_FROM or not SMTP_SENDER:
            raise RuntimeError("configure SMTP sender and reply-to first")
        return call("smtp-send", **{"from": SMTP_SENDER}, replyTo=SMTP_FROM, to=to, subject=subject, text=body, timeout=40)
    msg = EmailMessage()
    msg["To"] = to
    msg["Subject"] = subject
    msg.set_content(body)
    raw = base64.urlsafe_b64encode(msg.as_bytes()).decode()
    return call(f"{acc}-send", "messages/send", raw=raw, timeout=40)


def from_account(text):
    """Which mailbox to send from: 'from my work email' -> SMTP; 'second gmail' -> gmail2; else gmail1."""
    t = text.lower()
    if re.search(r"\b(work|company|business|management)\b.*\b(mail|email|account)\b", t):
        return "smtp"
    acc = accounts()
    for a in GMAIL:
        if acc.get(a) and acc[a].split("@")[0].lower() in t:
            return a
    if re.search(r"\b(second|other|2nd|another)\b.*\b(gmail|mail|email|account)\b", t):
        return "gmail2"
    return "gmail1"


def sender_label(acc):
    return SMTP_FROM if acc == "smtp" else (accounts().get(acc) or acc)


def confirm_out(r, msg, acc):
    subject, body = compose(msg, r["name"] or r["email"])
    say = (f'Email to {r["name"] or r["email"]} at {r["email"]}, from {sender_label(acc)}. Subject: {subject}. '
           f'{re.sub(r"\\s+", " ", body)[:400]} — shall I send it, sir?')
    return dict(say=say, expect=True, card=L("Email draft", [dict(title=f"To: {r['email']}", sub=f"From: {sender_label(acc)}"),
                                                           dict(title=subject, sub=body[:600])]),
                pending=dict(kind="mail_send", to=r["email"], name=r["name"] or r["email"], subject=subject, body=body, acc=acc))


# ---------------- skills ----------------
@skill("mail_read",
       [r"\b(?:check|read|show|open|any|got|have i got|do i have)\b.*\b(?:new |unread |latest |recent )?(?:e-?mails?|g?mails?|inbox)\b(?!.*\b(?:to|send)\b)",
        r"^(?:e-?mails?|inbox|my mail)\??$"],
       ["check my email", "any new emails", "read my emails"], help="“any new emails”, “read my emails from Avery”", group="Email", priority=2)
def mail_read(s, text):
    if not configured():
        return dict(say="Email isn't connected yet, sir.")
    m = re.search(r"\bfrom (?P<who>[a-z][\w .'-]+?)(?:\s+(?:today|yesterday|this week))?$", text.lower())
    q = "is:unread newer_than:3d -category:promotions -category:social"
    if m:
        r, cands = pick(m.group("who"))
        q = f"from:{r['email']} newer_than:30d" if r else f"from:({m.group('who')}) newer_than:30d"
    t = text.lower()
    accs = (["gmail2"] if re.search(r"\b(second|other|2nd|gmail ?2|college|old)\b", t)
            else ["gmail1"] if re.search(r"\b(first|main|primary|1st|gmail ?1|personal)\b", t) else GMAIL)
    items = search(q, limit=8, accs=accs)
    if not items:
        return dict(say="No new emails, sir." if not m else f"Nothing recent from {m.group('who')}, sir.")
    lines = "\n".join(f"- {_who(i['frm'])}: {i['subject']} — {i['snippet'][:160]}" for i in items)
    say = llm.race([{"role": "system", "content": "You are JARVIS reading the owner's emails aloud. In 1-3 short spoken sentences say how many and "
                                                  "the important ones (who + what), address him as sir, no lists, no markdown."},
                    {"role": "user", "content": lines}], timeout=6, max_tokens=200) \
        or f"{len(items)} emails, sir. Latest from {_who(items[0]['frm'])}: {items[0]['subject']}."
    return dict(say=say, card=L("Email", [dict(title=f"{_who(i['frm'])} — {i['subject']}", sub=i["snippet"][:200]) for i in items]))


@skill("mail_search",
       [r"\b(?:find|search|look for|show me|search for)\b\s+(?:the |my |an |all )?(?:e-?mails?|mails?)\s+(?P<how>from|about|regarding|with|by)\s+(?P<q>.+)$"],
       ["find emails from Avery", "search emails about visa"], help="“find emails about the visa”", group="Email", priority=2)
def mail_search(s, text):
    if not configured():
        return dict(say="Email isn't connected yet, sir.")
    q = s["q"].strip(" ?.")
    if s["how"] in ("from", "by"):
        r, _ = pick(q)
        gq = f"from:{r['email']}" if r else f"from:({q})"
    else:
        gq = q
    items = search(gq, limit=8)
    if not items:
        return dict(say=f"I found no emails {s['how']} {q}, sir.")
    i = items[0]
    return dict(say=f"{len(items)} found, sir. The latest is from {_who(i['frm'])}: {i['subject']}.",
                card=L(f"Emails {s['how']} {q}", [dict(title=f"{_who(x['frm'])} — {x['subject']}",
                                                       sub=datetime.fromtimestamp(x["at"], TZ).strftime("%d %b") + " · " + x["snippet"][:180]) for x in items]))


@skill("mail_send",
       [r"^(?:please )?(?:send|write|draft|compose)\s+(?:an |a )?(?:e-?mail|mail)\s+to\s+(?P<who>.+?)\s+(?:saying|that|about|telling (?:him|her|them)|to say|and say|with)\s+(?P<msg>.+)$",
        r"^(?:please )?e-?mail\s+(?P<who>.+?)\s+(?:saying|that|about|telling (?:him|her|them)|to say|and say)\s+(?P<msg>.+)$"],
       ["send an email to Avery saying i will be late"], help="“email Avery saying the meeting moved to Friday”",
       group="Email", priority=3)
def mail_send(s, text):
    if not configured():
        return dict(say="Email isn't connected yet, sir.")
    acc = from_account(text)
    who = re.sub(r"\s+from my (?:work|second|other|gmail|personal)\b.*$", "", s["who"]).strip()
    r, cands = pick(who, text)
    if r:
        return confirm_out(r, s["msg"], acc)
    if cands:
        opts = "; ".join(f"{n + 1}. {label(c)}" for n, c in enumerate(cands))
        return dict(say=f"I have {len(cands)} people like that, sir: {opts}. Which one?", expect=True,
                    pending=dict(kind="mail_pick", cands=cands, msg=s["msg"], acc=acc))
    return dict(say=f"I couldn't find {who} in your emails, sir. Type their email address in the app, or tell me where you know them from.")


NUM = {"one": 1, "first": 1, "1": 1, "two": 2, "second": 2, "2": 2, "three": 3, "third": 3, "3": 3, "four": 4, "fourth": 4, "4": 4}


def choose(t, cands):
    """The owner's answer to 'which one?': a number, part of the address / name / domain."""
    for w, n in NUM.items():
        if re.search(rf"\b{w}\b", t) and n <= len(cands):
            return cands[n - 1]
    best = max(cands, key=lambda c: max(fuzz.partial_ratio(t, c["email"].lower()), max([fuzz.partial_ratio(t, x.lower()) for x in json.loads(c["names"] or "[]")] + [0])))
    hay = lambda c: (c["email"] + " " + c["names"]).lower()
    hits = [c for c in cands if any(w in hay(c) for w in re.findall(r"[a-z0-9]{3,}", t))]
    return hits[0] if len(hits) == 1 else (best if max(fuzz.partial_ratio(t, best["email"].lower()), 0) >= 80 else None)
