"""Tailored resume + cover letter for a job ad, from anywhere:
  - voice: “Jarvis, make a resume for this job” (the device sends its screen: address, page text, screenshot)
  - POST /api/resume/job from the Android share sheet / bubble menu and the Windows hotkey / tray
    {url?, text?, title?, selected?, visible?, image? (base64 screenshot), app?, device?, dry?}
Gather the job description from the device and the web, then submit it to Resume Matcher.
Jarvis clients follow the handoff only. The Resume Matcher dashboard tracks generation and links to the result."""
import asyncio, hashlib, html, json, logging, os, re, time, uuid
import httpx
from .engine import skill
from . import devices, llm
from .phone import AFTER, CLIENT

log = logging.getLogger("jarvis.jobs")
RESUME = os.environ.get("RESUME_URL", "http://resume-matcher:8000")
RESUME_WEB = os.environ.get("RESUME_WEB") or RESUME
UA = {"User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
      "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8", "Accept-Language": "en-US,en;q=0.9,de;q=0.8"}
JOBS: dict = {}          # id -> job (see start); kept 24 h
DEDUP_S = 3600           # the same job asked again within an hour -> the job already made / running
TAILOR = asyncio.Semaphore(1)   # serialize submission so repeated requests can find their existing job
WALL = re.compile(r"\b(sign ?in|log ?in|login|join now|create (?:an )?account|captcha|access denied|are you a robot|verify you are human|"
                  r"enable javascript|just a moment|cloudflare|anmelden|einloggen)\b", re.I)


JOBWORD = re.compile(r"(?i)resum|r[ée]sum|cv\b|cover|job|position|role|vacanc|application|bewerb|lebenslauf|stelle")
TARGET = re.compile(r"(?i)\b(?:on|in|from|at)\s+(?:my|the)\s+(?:(phone|mobile|handy|android|samsung)|(laptop|computer|pc|windows|desktop)|(ipad|tablet))\b")


class NotFound(Exception):
    pass


# ---------------------------------------------------------------- voice skill
@skill("job_resume",
       [r"\b(?:creat\w*|make|build|generate|prepare|tailor|write|draft|do|get)\b.{0,40}?\b(?:resume|resum[ae]|rezume|azuma|cv|cover ?letter|application)s?\b"
        r".{0,50}?\b(?:this|that|screen|page|current\w*|job|position|role|posting|vacancy|ad|here|looking)\b",
        r"\b(?:resume|cv|cover ?letter)s? for (?:this|that|the) (?:job|position|role|page|one|ad)\b",
        r"\bapply (?:for|to) this (?:job|position|role)\b"],
       ["create resume for this job", "make my resume and cover letter for this job", "tailor my cv to this job"],
       help="Job resume: open a job ad and say “create a resume for this job”", group="Apps", priority=3)
def job_resume(s, text):
    c = CLIENT.get() or {}
    if not JOBWORD.search(text):        # the AI agent picked this tool for something else (e.g. a mis-heard echo)
        return dict(say="")
    # "...that I'm seeing on my phone" said to the laptop: read the PHONE's screen (2026-11-22 it read the laptop's)
    m = TARGET.search(text)
    want = ("phone" if m.group(1) else "laptop" if m.group(2) else "ipad") if m else None
    here = "screen.context" in (c.get("caps") or [])
    if want and want != c.get("kind"):
        kind, who = want, want
    else:
        kind = None if here else "phone"
        who = (c.get("kind") or "phone") if here else "phone"
    return dict(say="Reading the job on your screen.", native=dict(action="screen.context", args={}, kind=kind),
                after="job_page", ctx=dict(notify=who if who in ("phone", "laptop", "ipad") else "phone"))


def _page_done(r, ctx):
    d = r.get("data") or {}
    if not r.get("ok") or not (d.get("url") or d.get("text") or d.get("screenshot")):
        err = r.get("error") or ""
        if "accessibility" in err.lower():
            return dict(say="I need screen reading first. I've opened Accessibility settings on your phone: tap Installed apps, then "
                            "Jarvis screen reading, turn it on, then ask me again.")
        return dict(say="I couldn't see a job page on your screen. Open the job ad and ask again.")
    job, old = start(d, source="voice", notify=ctx.get("notify") or "phone")
    if old and job["state"] == "done":
        return dict(say=f"I already made that one: {job.get('title') or 'the resume'} is ready at {job['link']}.")
    if old:
        return dict(say="I'm already working on that job. I'll let you know when it's ready.")
    return dict(say="I’ll find the job description and send it to Resume Matcher. Check its dashboard for progress and the finished résumé.")


AFTER["job_page"] = _page_done


# ---------------------------------------------------------------- jobs
def _job_url(url: str) -> str:
    """The direct link to the opened job when the address is a search page with the job's id in it."""
    m = re.search(r"(?:indeed\.[a-z.]+).*?[?&](?:vjk|jk)=([0-9a-f]+)", url)
    if m:
        host = re.search(r"([a-z]{2,3}\.)?indeed\.[a-z.]+", url).group(0)
        return f"https://{host}/viewjob?jk={m.group(1)}"
    m = re.search(r"linkedin\.com/.*?currentJobId=(\d+)", url)
    if m:
        return f"https://www.linkedin.com/jobs/view/{m.group(1)}/"
    return url


def norm_url(url: str) -> str:
    url = (url or "").strip()
    if url and not url.startswith("http") and "." in url.split("/")[0] and " " not in url:
        url = "https://" + url
    if not re.match(r"https?://[^\s/]+\.[^\s/]+", url):
        return ""
    url = _job_url(url.split("#")[0])
    url = re.sub(r"(?<=[?&])(?:utm_\w+|gclid|fbclid|trk|trackingId|refId|ref|src|source|origin)=[^&]*&?", "", url)
    return url.rstrip("?&")


def _image(d: dict) -> str:
    im = str(d.get("image") or d.get("screenshot") or "")
    return im.split(",", 1)[1] if im.startswith("data:") else im


def _key(d: dict) -> str:
    dry = "dry:" if d.get("dry") else ""
    url = norm_url(d.get("url") or "")
    if url and not re.search(r"linkedin\.com/feed|indeed\.[a-z.]+/?(?:\?|$)|/jobs/search|/jobs/collections", url):
        return dry + "u:" + url.lower()
    t = re.sub(r"\s+", " ", (d.get("selected") or d.get("text") or "")).strip()[:3000]
    if t:
        return dry + "t:" + hashlib.md5(t.encode()).hexdigest()
    return dry + "i:" + hashlib.md5(_image(d)[:300000].encode()).hexdigest()


def public(j: dict) -> dict:
    out = {k: j.get(k) for k in ("id", "state", "step", "title", "role", "company", "url", "link", "resume_id", "error", "how", "started", "finished")}
    out["elapsed"] = int((j.get("finished") or time.time()) - j["started"])
    if j.get("resume_id"):
        out["pdf"] = f"/api/resume/job/{j['id']}/pdf?doc=resume"
        if j.get("has_cover"):
            out["cover_pdf"] = f"/api/resume/job/{j['id']}/pdf?doc=cover"
    if j.get("dry"):
        out.update(dry=True, description=j.get("jd") or "")
    return out


def get(jid: str, poll=False):
    j = JOBS.get(jid)
    if j and poll:
        j["polled"] = time.time()
    return j


def start(d: dict, source="api", notify=None):
    """-> (job, existing). The same job asked again within an hour returns the job already made or running."""
    now = time.time()
    for k in [k for k, j in JOBS.items() if now - j["started"] > 86400]:
        JOBS.pop(k, None)
    key = _key(d)
    for j in sorted(JOBS.values(), key=lambda j: -j["started"]):
        if j["key"] == key and j["state"] not in {"failed", "queued"} and now - j["started"] < DEDUP_S:
            return j, True
    jid = uuid.uuid4().hex[:12]
    j = dict(id=jid, key=key, state="working", step="Starting", started=now, finished=None, source=source, notify=notify,
             device=str(d.get("device") or "")[:20], polled=now if source == "api" else 0, title="", role="", company="",
             url=norm_url(d.get("url") or ""), link="", resume_id="", error="", how=[], dry=bool(d.get("dry")))
    JOBS[jid] = j
    asyncio.get_running_loop().create_task(_run(j, d))
    return j, False


async def _run(j: dict, d: dict):
    try:
        info = await _gather(j, d)
        j.update(role=info["role"], company=info["company"], title=f"{info['role']} @ {info['company']}" if info["company"] else info["role"])
        if j["dry"]:
            j.update(state="done", step="Job description found (test run: no resume made)", jd=info["jd"])
            return
        j["step"] = "Sending the job to Resume Matcher"
        async with TAILOR:
            await _queue_tailoring(info, hashlib.sha256(j["key"].encode()).hexdigest(), j["title"])
        j.update(state="queued", step="Check the Resume Matcher dashboard", link=f"{RESUME_WEB}/dashboard")
    except NotFound as e:
        j.update(state="failed", step="Job not found", error=str(e))
    except Exception as e:  # noqa: BLE001
        log.warning("resume job %s failed: %r", j["id"], e)
        j.update(state="failed", step="Failed", error=str(e)[:300] or type(e).__name__)
    finally:
        j["finished"] = time.time()
        log.info("resume job %s %s in %d s via %s: %s", j["id"], j["state"], j["finished"] - j["started"], "+".join(j["how"]), j.get("title") or j.get("error"))
        if not j["dry"] and j["state"] != "queued":
            await _tell(j)


async def _tell(j: dict):
    """Voice jobs always get a notification; app jobs only when the app stopped polling (it shows its own)."""
    kind = j.get("notify")
    if not kind and j["source"] == "api" and time.time() - (j.get("polled") or 0) > 45:
        kind = j.get("device") or "phone"
    if not kind:
        return
    if j["state"] == "done":
        title, body = "Jarvis: resume ready", f"Resume and cover letter for {j['title']} are ready: {j['link']}"
    else:
        title, body = "Jarvis: resume failed", f"I couldn't prepare the resume: {j.get('error')}"
    for k in dict.fromkeys((kind, "phone")):
        did, _ = devices.find(k, "notify")
        if did:
            try:
                await devices.run(did, "notify", dict(title=title, body=body, url=j.get("link") or ""), timeout=10)
                return
            except Exception:  # noqa: BLE001
                pass


# ---------------------------------------------------------------- finding the job description
def _text(raw: str) -> str:
    raw = re.sub(r"(?is)<(script|style|noscript|svg|header|footer|nav|form|button|select)[^>]*>.*?</\1>", " ", raw)
    raw = re.sub(r"(?i)<br\s*/?>|</(p|li|h\d|div|tr|section|article)>", "\n", raw)
    raw = html.unescape(re.sub(r"<[^>]+>", " ", raw))
    return re.sub(r"\n\s*\n+", "\n\n", re.sub(r"[ \t\r\f\v]+", " ", raw)).strip()


def _ld_job(raw: str) -> dict:
    """schema.org JobPosting (most job boards and ATSs embed it: Greenhouse, Lever, StepStone, LinkedIn, Indeed...)."""
    for m in re.finditer(r'(?is)<script[^>]+application/ld\+json[^>]*>(.*?)</script>', raw):
        body = m.group(1).strip()
        try:
            data = json.loads(body)
        except ValueError:
            try:
                data = json.loads(html.unescape(body))
            except ValueError:
                continue
        stack = [data]
        while stack:
            x = stack.pop()
            if isinstance(x, list):
                stack += x
            elif isinstance(x, dict):
                if "@graph" in x:
                    stack.append(x["@graph"])
                t = x.get("@type")
                if t == "JobPosting" or (isinstance(t, list) and "JobPosting" in t):
                    org = x.get("hiringOrganization") or {}
                    loc = x.get("jobLocation") or {}
                    loc = loc[0] if isinstance(loc, list) and loc else loc
                    addr = (loc.get("address") or {}) if isinstance(loc, dict) else {}
                    place = ", ".join(addr[k] for k in ("addressLocality", "addressRegion", "addressCountry")
                                      if isinstance(addr, dict) and isinstance(addr.get(k), str) and addr.get(k))
                    return dict(role=str(x.get("title") or "").strip(), company=str(org.get("name") if isinstance(org, dict) else org or "").strip(),
                                location=place, description=_text(html.unescape(str(x.get("description") or ""))))
    return {}


async def _fetch(url: str):
    """-> (page text, json-ld job or {}, walled). Server-side with a browser UA; job boards often block or wall it."""
    try:
        async with httpx.AsyncClient(timeout=20, follow_redirects=True, headers=UA) as c:
            r = await c.get(url)
    except httpx.HTTPError as e:
        log.info("resume job: fetch %s: %r", url, e)
        return "", {}, True
    if r.status_code >= 400 or "html" not in r.headers.get("content-type", "html"):
        return "", {}, True
    ld = _ld_job(r.text)
    t = _text(r.text)
    walled = len(t) < 800 or (len(t) < 3000 and bool(WALL.search(t[:3000])))
    return t, ld, walled


async def _vision(image: str, hints: str) -> dict:
    """A vision model reads the screenshot: which job is open and its text."""
    prompt = ("This is a screenshot of a phone or laptop screen showing a job advertisement (possibly one job opened on top of a list "
              "of other jobs, or a social-media post about a job). Identify the ONE job that is opened / in focus (the big title with its "
              "description), not the jobs in a list behind it. Return ONLY JSON: {\"found\": bool, \"title\": str, \"company\": str, "
              "\"location\": str, \"text\": str} where text is ALL the text of that job ad you can read, transcribed faithfully "
              "(about the company, tasks, requirements, what they offer, how to apply), without menus or buttons.")
    content = [{"type": "text", "text": prompt + (f"\n\nWhat the device also saw (hints):\n{hints[:4000]}" if hints.strip() else "")},
               {"type": "image_url", "image_url": {"url": "data:image/jpeg;base64," + image}}]
    out = await asyncio.to_thread(llm.race, [{"role": "user", "content": content}], 75.0, 3500, 0.1, lambda o: "{" in o, llm.VISION, 3)
    if not out:
        return {}
    try:
        return llm._json(out)
    except ValueError:
        return {"found": True, "text": out}


def _free():
    p = next((p for p in llm.load() if p.get("id") == "freellm"), None)
    if not p or not p.get("key"):
        raise RuntimeError("the free AI gateway isn't set up")
    return p


async def _search(q: str) -> str:
    p = _free()
    return await asyncio.to_thread(llm.web_search, q, p["key"])


async def _ai_job(material: str) -> dict:
    """The clean job description; FreeLLM's auto routing sometimes 502s (all models busy), so the smart profile and then a
    Gemini model get a turn."""
    err = None
    for model in (_free().get("model") or "auto", "auto:jarvis-smart", "gemini-3.5-flash"):
        try:
            out = await _ai_job1(material, model)
            if out.get("description") or out.get("found") is False:
                return out
        except Exception as e:  # noqa: BLE001
            err = e
            log.info("resume job: clean-up with %s failed: %r", model, e)
    raise err or RuntimeError("no clean-up answer")


async def _ai_job1(material: str, model: str) -> dict:
    p = _free()
    async with httpx.AsyncClient(timeout=120) as c:
        r = await c.post(p["base"].rstrip("/") + "/chat/completions", headers={"Authorization": f'Bearer {p["key"]}'}, json=dict(
            model=model, temperature=0.1, max_tokens=8000, response_format={"type": "json_object"},
            messages=[{"role": "system", "content":
                       "You get text gathered about ONE job advertisement (from the page, the screen, a screenshot or web search). Return JSON: "
                       "{\"found\": true|false, \"company\": str, \"role\": str, \"location\": str, \"description\": str}. "
                       "description = the complete job description as written in the ad (about the company/team, tasks, "
                       "requirements, what they offer, how to apply), copied faithfully, no menus, cookie text, sign-in prompts or other jobs. "
                       "Never invent requirements. found=false if the text is not about a job ad."},
                      {"role": "user", "content": material[:26000]}]))
        r.raise_for_status()
        return llm._json(r.json()["choices"][0]["message"]["content"])


async def _gather(j: dict, d: dict) -> dict:
    """-> {role, company, location, jd (text for Resume Matcher)}; raises NotFound."""
    url, title = j["url"], str(d.get("title") or "")[:300]
    selected = str(d.get("selected") or "").strip()[:30000]
    dev = str(d.get("text") or "").strip()[:30000]
    visible = str(d.get("visible") or "").strip()[:8000]
    image = _image(d)
    how = j["how"]
    try:   # what Jarvis got, for checking later (no image)
        open("/data/last_screen.json", "w").write(json.dumps({k: (v if k not in ("image", "screenshot") else bool(v)) for k, v in d.items()}))
    except Exception:  # noqa: BLE001
        pass

    j["step"] = "Reading the job page" if url else "Reading the job"
    tasks = {}
    if url and len(selected) < 400:
        tasks["page"] = asyncio.create_task(_fetch(url))
    if image and len(selected) < 400:
        tasks["vision"] = asyncio.create_task(_vision(image, f"Address: {url}\nTitle: {title}\nApp: {d.get('app') or ''}\nVisible text:\n{visible or dev[:4000]}"))
        j["step"] = "Reading the job (page + screenshot)"
    page, ld, walled = (await tasks["page"]) if "page" in tasks else ("", {}, True)
    seen = {}
    if "vision" in tasks:
        try:
            seen = await tasks["vision"] or {}
        except Exception as e:  # noqa: BLE001
            log.info("resume job: vision failed: %r", e)
    if seen.get("found") is False and not seen.get("text"):
        seen = {}
    name = " ".join(str(x) for x in (seen.get("title"), seen.get("company"), seen.get("location")) if x)

    # the best direct source
    if len(selected) >= 300:
        base, src = selected, "selected text"
    elif len(ld.get("description") or "") >= 400:
        base, src = f"{ld['role']}\n{ld['company']}\n{ld['location']}\n\n{ld['description']}", "page (job posting data)"
    elif page and not walled and len(page) >= 1500:
        base, src = page, "page"
    elif len(dev) >= 1200 and not (len(dev) < 3000 and WALL.search(dev[:3000])):
        base, src = dev, "device text"
    elif len(str(seen.get("text") or "")) >= 400:
        base, src = str(seen["text"]), "screenshot"
    else:
        base, src = "\n\n".join(x for x in (selected, page if not walled else "", dev, str(seen.get("text") or "")) if x), "what was on the screen"
    how.append(src)

    # thin: look for the same job on the web (the company's own posting usually has the full text)
    found, extra = "", ""
    if len(base) < 1500:
        j["step"] = "Searching the web for the full job description"
        how.append("web search")
        hint = name or (f"{ld.get('role')} {ld.get('company')}" if ld.get("role") else "") or title or (visible.split("\n")[0] if visible else "") \
            or (selected or dev)[:120] or url
        for q in (f"{hint[:160]} job", f"{hint[:160]} job description requirements"):
            try:
                found += "\n" + await _search(q)
            except Exception:  # noqa: BLE001
                pass
        words = [w.lower() for w in re.findall(r"[A-Za-zÄÖÜäöüß]{5,}", str(seen.get("title") or ld.get("role") or title))][:6]
        for link in list(dict.fromkeys(re.findall(r"(?:https?://)?(?:[\w-]+\.)+[a-z]{2,}/[^\s)\]>\"']+", found)))[:6]:
            if len(extra) > 3000 or re.search(r"indeed\.|linkedin\.|glassdoor\.|/apply/|login|signin", link):
                continue
            t, l2, w2 = await _fetch(link if link.startswith("http") else "https://" + link)
            t = l2.get("description") or ("" if w2 else t)
            if t and (not words or sum(w in t.lower() for w in words) >= max(1, len(words) // 2)):
                extra += f"\n\n[{link}]\n" + t[:12000]

    # one clean job description
    j["step"] = "Cleaning up the job description"
    material = (f"THE JOB: {name or ld.get('role') or title or '(see below)'}\nURL: {url}\n\nMAIN SOURCE ({src}):\n{base[:16000]}"
                + (f"\n\nVISIBLE ON SCREEN:\n{seen.get('text') or ''}\n{visible[:3000]}" if src not in ("screenshot", "selected text") and (seen or visible) else "")
                + (f"\n\nOTHER PAGES:\n{extra[:8000]}" if extra else "") + (f"\n\nWEB SEARCH:\n{found[:6000]}" if found else ""))
    job = {}
    if len(material) > 700:
        try:
            job = await _ai_job(material + (f"\n\nOnly describe THE JOB: {name}." if name else ""))
        except Exception as e:  # noqa: BLE001
            log.info("resume job: clean-up failed: %r", e)
    if job.get("found") is False and not seen.get("found") and src != "selected text":
        raise NotFound(f"That doesn't look like a job ad ({url or title or 'no address'}). Open the job ad itself, select its text, "
                       "or share the job's link.")
    if not job or not job.get("found") or len(str(job.get("description") or "")) < 300:
        raw = "\n\n".join(x for x in (base, extra, found) if x)
        job = dict(found=len(raw) > 400 or bool(name), role=seen.get("title") or ld.get("role") or title or "Job",
                   company=seen.get("company") or ld.get("company") or "", location=seen.get("location") or ld.get("location") or "",
                   description=raw[:15000])
    if not job.get("found") or len(str(job.get("description") or "")) < 200:
        raise NotFound(f"I couldn't find a job description in that ({url or title or 'no address'}). Open the job ad itself, select its text, "
                       "or share the job's link.")
    role = str(job.get("role") or seen.get("title") or ld.get("role") or "Job").strip()[:150]
    company = str(job.get("company") or seen.get("company") or ld.get("company") or "").strip()[:120]
    links = " ".join(dict.fromkeys(re.findall(r"https?://[^\s)\]>\"']+", found)))[:600] if found else ""
    jd = (f"{role}\n{company}\n{job.get('location') or ''}\n" + (f"Job ad: {url}\n" if url else "") + (f"Other sources: {links}\n" if links else "")
          + f"\n{job['description']}")
    return dict(role=role, company=company, location=job.get("location") or "", jd=jd)


# ---------------------------------------------------------------- Resume Matcher
async def _queue_tailoring(info: dict, key: str, title: str) -> None:
    async with httpx.AsyncClient(base_url=RESUME + "/api/v1", timeout=30) as c:
        response = await c.get("/resumes/list", params={"include_master": "true"})
        response.raise_for_status()
        lst = response.json()
        items = lst.get("data") if isinstance(lst, dict) else lst
        master = next((x for x in items or [] if x.get("is_master")), None)
        if not master:
            raise RuntimeError("no master resume in the resume app")
        existing = await c.get("/resumes/background", params={"key": key})
        existing.raise_for_status()
        if existing.json():
            return
        response = await c.post("/jobs/upload", json={"job_descriptions": [info["jd"]], "resume_id": master["resume_id"]})
        response.raise_for_status()
        job_id = response.json().get("job_id")
        if isinstance(job_id, list):
            job_id = next(iter(job_id), None)
        if not job_id:
            raise RuntimeError("the resume app did not return a job ID")
        response = await c.post("/resumes/background", json={
            "resume_id": master["resume_id"], "job_id": job_id, "title": title[:300], "key": key,
        })
        if response.status_code == 429:
            raise RuntimeError("the resume queue is full; try again shortly")
        response.raise_for_status()


async def pdf(j: dict, doc: str):
    """(bytes, filename) of the tailored resume or cover letter PDF."""
    rid = j["resume_id"]
    path = f"/resumes/{rid}/cover-letter/pdf" if doc == "cover" else f"/resumes/{rid}/pdf"
    async with httpx.AsyncClient(base_url=RESUME + "/api/v1", timeout=120) as c:
        r = await c.get(path)
    r.raise_for_status()
    stem = re.sub(r"[^\w]+", "_", f"{j.get('role') or 'Job'} {j.get('company') or ''}").strip("_")[:60]
    return r.content, f"{'Cover_letter' if doc == 'cover' else 'Resume'}_{stem}.pdf"


@skill("bubble", [r"\b(?P<op>show|turn on|enable|start|open|hide|turn off|disable|remove|close)\b.*\b(?:bubble|floating (?:button|icon|jarvis)|overlay)\b"],
       ["show the bubble", "hide the floating bubble"], help="Floating bubble: “show the bubble” / “hide the bubble”", group="Apps", priority=2)
def bubble(s, text):
    on = s.get("op") in ("show", "turn on", "enable", "start", "open")
    kind = None if "bubble.show" in (CLIENT.get().get("caps") or []) else "phone"
    return dict(say="", native=dict(action="bubble.show" if on else "bubble.hide", args={}, kind=kind),
                after="bubble", ctx=dict(on=on))


def _bubble_done(r, ctx):
    if r.get("ok"):
        return dict(say="The bubble is on. Tap it anytime to talk to me." if ctx.get("on") else "Bubble hidden.")
    if r.get("error") == "overlay":
        return dict(say="Please allow 'Display over other apps' for Jarvis on the screen I just opened, then say show the bubble again.")
    return dict(say=f"I couldn't change the bubble: {r.get('error') or 'no answer from the phone'}.")


AFTER["bubble"] = _bubble_done
