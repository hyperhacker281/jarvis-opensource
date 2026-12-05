"""Everything Jarvis can do without AI. Each @skill returns {say, card?}. Cards are drawn on screen by the client:
list (title + items), stats (tiles), status (name + ok/bad), timer, vault (checked in the browser), help."""
import os, re, shutil, sqlite3, time
from datetime import datetime
from zoneinfo import ZoneInfo
from rapidfuzz import fuzz, process, utils
P = utils.default_process
from .engine import skill, span, number, device_kind, catalog
from .services import encore, jellyfin, clipvault, reeladd, coolify, tailscale_status

import contextvars, random, time as _t
CLIENT = contextvars.ContextVar("client", default={})   # the device Jarvis is talking on: {kind, playing, song}
TZ = ZoneInfo(os.environ.get("TZ", "Europe/Berlin"))


def sure():
    # 2026-11-17 owner: no "On it / Certainly" in front of answers, say the result straight away
    return ""
DB = os.environ.get("JARVIS_DB", "/data/jarvis.db")


_wal = False


def db():
    global _wal
    c = sqlite3.connect(DB, timeout=30)      # wait for a busy writer instead of failing with "database is locked"
    c.row_factory = sqlite3.Row
    if not _wal:                              # readers no longer block the writer (heartbeats + summaries + answers)
        c.execute("pragma journal_mode=wal")
        _wal = True
    c.execute("create table if not exists notes (id integer primary key, text text, at real)")
    c.execute("create table if not exists history (id integer primary key, said text, skill text, reply text, at real)")
    c.execute("create table if not exists kv (k text primary key, v text)")
    return c


def devname(n):
    """Clipvault / Tailscale device names as spoken words."""
    n = str(n or "")
    if n in ("📱", "Android phone") or n.lower().startswith("galaxy"):
        return "phone"
    if n.lower() in ("localhost", "ipad"):
        return "iPad"
    if n.upper().startswith("LAPTOP") or n == "Windows laptop":
        return "laptop"
    return n


def L(title, items, **kw):
    return dict(type="list", title=title, items=items, **kw)


def ago(ts):
    s = time.time() - ts
    return "just now" if s < 90 else f"{int(s // 60)} minutes ago" if s < 3600 else f"{int(s // 3600)} hours ago" if s < 86400 else f"{int(s // 86400)} days ago"


# ======================= MUSIC (Encore) =======================
def stats(rng):
    return encore.get("/api/stats", range=rng)


@skill("top_songs", [r"\b(top|most played|most listened|favourite|highest|best|number one|most)\b.*\b(songs?|tracks?|tunes?)\b",
                     r"\b(songs?|tracks?)\b.*\b(most|top)\b.*\b(played|listened)\b"],
       ["what is my top song", "most played song this week", "my favourite songs"], help="Your top songs (today, this week, month, year, all time)", group="Music")
def top_songs(s, text):
    rng, words = span(text)
    d = stats(rng)
    top = d.get("top_songs") or []
    if not top:
        return dict(say=f"You haven't played anything {words} yet.")
    t = top[0]
    items = [dict(title=x["title"], sub=f'{x["artist"]} · {x["plays"]} plays', play=dict(kind="song", id=x["id"])) for x in top[:10]]
    return dict(say=f'Your top song {words} is {t["title"]} by {t["artist"]}, with {t["plays"]} plays.', card=L(f"Top songs {words}", items))


@skill("top_artists", [r"\b(top|most played|most listened|favourite|best|most)\b.*\b(artists?|singers?|bands?)\b",
                       r"\bwho do i (listen to|play) (the )?most\b"],
       ["who is my top artist", "most played artist"], help="Your top artists", group="Music")
def top_artists(s, text):
    rng, words = span(text)
    top = stats(rng).get("top_artists") or []
    if not top:
        return dict(say=f"No listening {words} yet.")
    items = [dict(title=x["name"], sub=f'{x["plays"]} plays · {round(x.get("minutes", 0))} min') for x in top[:10]]
    return dict(say=f'Your top artist {words} is {top[0]["name"]} with {top[0]["plays"]} plays.', card=L(f"Top artists {words}", items))


@skill("listening_time", [r"\bhow (much|long|many (hours|minutes))\b.*\b(listen|music|played)\b", r"\blistening (time|stats|statistics)\b",
                          r"\bmusic stats\b"], ["how much music did i listen to", "listening stats"], help="How much you listened, skips and likes", group="Music")
def listening_time(s, text):
    rng, words = span(text)
    t = stats(rng).get("totals") or {}
    m = round(t.get("minutes", 0))
    hrs = f"{m // 60} hours {m % 60} minutes" if m >= 60 else f"{m} minutes"
    tiles = [dict(label="Listening", value=hrs), dict(label="Plays", value=t.get("plays", 0)), dict(label="Skips", value=t.get("skips", 0)),
             dict(label="Songs", value=t.get("songs", 0)), dict(label="Artists", value=t.get("artists", 0)), dict(label="Streak", value=f'{t.get("streak", 0)} days')]
    return dict(say=f'{words.capitalize()} you listened for {hrs}: {t.get("plays", 0)} plays and {t.get("skips", 0)} skips.',
                card=dict(type="stats", title=f"Music {words}", tiles=tiles))


@skill("most_skipped", [r"\bskip"], ["what songs do i skip the most"], help="Songs you skip most", group="Music")
def most_skipped(s, text):
    rng, words = span(text)
    top = stats(rng).get("most_skipped") or []
    if not top:
        return dict(say=f"You haven't skipped anything {words}.")
    items = [dict(title=x["title"], sub=f'{x["artist"]} · skipped {x["skips"]}×') for x in top[:10]]
    return dict(say=f'The song you skip most {words} is {top[0]["title"]} by {top[0]["artist"]}.', card=L(f"Most skipped {words}", items))


def players():
    return encore.get("/api/connect/devices") or []


def pick_player(devs, kind=None):
    if kind:
        for d in devs:
            if device_kind(f'{d["name"]} {d["kind"]}'.lower()) == kind:
                return d
        return None
    playing = [d for d in devs if (d.get("state") or {}).get("playing")]
    return (playing or [d for d in devs if (d.get("state") or {}).get("song")] or devs or [None])[0]


@skill("now_playing", [r"\bwhat (is|song is) (playing|this song)\b", r"^what is on$", r"\b(now playing|current song|which song is this|what song is this|who sings this|what is this song|which song is playing)\b",
                     r"\bwho is (this|the) (singer|artist|song)\b", r"\bwho (is )?(singing|sings) (this|it)\b"],
       ["what is playing", "which song is this"], help="What's playing on your devices", group="Music")
def now_playing(s, text):
    loc = CLIENT.get().get("song")
    if loc and CLIENT.get().get("playing"):
        return dict(say=f'This is {loc.get("title")} by {loc.get("artist")}.')
    devs = [d for d in players() if (d.get("state") or {}).get("song")]
    vids = [x for x in jellyfin.req("GET", "/Sessions") if x.get("NowPlayingItem")]
    if not devs and not vids:
        return dict(say="Nothing is playing right now.")
    items, says = [], []
    for d in devs:
        st = d["state"]
        items.append(dict(title=st["song"]["title"], sub=f'{st["song"]["artist"]} · {d["name"]} · {"playing" if st.get("playing") else "paused"}'))
        says.append(f'{st["song"]["title"]} by {st["song"]["artist"]} on {d["name"]}')
    for v in vids:
        items.append(dict(title=v["NowPlayingItem"]["Name"], sub=f'Video · {v.get("DeviceName")}'))
        says.append(f'the video {v["NowPlayingItem"]["Name"]} on {v.get("DeviceName")}')
    return dict(say="Playing " + " and ".join(says) + ".", card=L("Now playing", items))


_INDEX = {"t": 0, "songs": []}


def _norm(t):
    """Spelling-tolerant form for Hindi/English titles: laagi=lagi, dil-e=dile, ee=i, oo=u, no (From ...)."""
    import unicodedata
    t = unicodedata.normalize("NFKD", (t or "").lower())
    t = "".join(c for c in t if not unicodedata.combining(c))
    t = re.sub(r"\((from|feat|ft|with)[^)]*\)|\[[^]]*\]", " ", t)
    t = re.sub(r"[^a-z0-9 ]+", " ", t)
    for a, b in (("aa", "a"), ("ee", "i"), ("oo", "u"), ("ii", "i"), ("w", "v"), ("ph", "f"), ("z", "j"), ("y", "i"), ("sh", "s"), ("kh", "k"), ("q", "k")):
        t = t.replace(a, b)
    t = re.sub(r"(.)\1+", r"\1", t)
    return " ".join(t.split())


def song_index():
    """Every song in the library (refreshed every 30 min), for fuzzy matching when the exact search finds nothing."""
    if time.time() - _INDEX["t"] < 1800 and _INDEX["songs"]:
        return _INDEX["songs"]
    out, off = [], 0
    while off < 20000:
        r = encore.sub("search3", query="", songCount=500, songOffset=off, artistCount=0, albumCount=0).get("searchResult3", {}).get("song", [])
        out += r
        if len(r) < 500:
            break
        off += 500
    for x in out:
        x["_n"], x["_na"] = _norm(x.get("title")), _norm(x.get("artist"))
    _INDEX.update(t=time.time(), songs=out)
    return out


def fuzzy_songs(q, limit=20, floor=80):
    nq = _norm(re.sub(r"\b(song|songs|track|by|the)\b", " ", q))
    if not nq:
        return []
    songs = song_index()
    scored = []
    for x in songs:
        sc = max(fuzz.ratio(nq, x["_n"]), fuzz.token_set_ratio(nq, x["_n"] + " " + x["_na"]) - 4, fuzz.partial_ratio(nq, x["_n"]) - 8 if len(nq) > 5 else 0)
        if sc >= floor:
            scored.append((sc, x))
    scored.sort(key=lambda p: -p[0])
    return [x for _, x in scored[:limit]]


def find_songs(q):
    """Songs for a spoken request: a mood/genre mix, liked songs, a playlist, an artist or a song title."""
    ql = re.sub(r"(?:^|\s+)(?:for me|for us|please|now|right now|for a while)$", "", q.lower().strip()).strip()
    if re.fullmatch(r"(?:a |an |some |any |me )?(?:random |nice |good |new )?(?:songs?|music|something|anything|tracks?|tunes?)?", ql):
        import random as _r   # "play a song", "play some music", "play something": a random mix of the whole library
        lib = song_index()
        return "a random mix of your music", _r.sample(lib, min(60, len(lib)))
    mixes = encore.get("/api/mixes")
    names = [(k, m["name"]) for k, ms in (("mood", mixes.get("moods", [])), ("genre", mixes.get("genres", []))) for m in ms] if isinstance(mixes, dict) else []
    word = re.sub(r"\b(some|music|songs|mix|playlist|the|my)\b", "", ql).strip()
    if names and word:
        best = process.extractOne(word, [n for _, n in names], scorer=fuzz.WRatio, processor=P)
        if best and best[1] >= 88:
            kind, name = names[best[2]]
            d = encore.get(f"/api/mixes/{kind}/{name}")
            return f"the {name} mix", d.get("songs", d if isinstance(d, list) else [])
    pls = encore.sub("getPlaylists").get("playlists", {}).get("playlist", [])
    if pls and word:
        best = max((process.extractOne(x, [p["name"] for p in pls], scorer=fuzz.WRatio, processor=P) for x in (word, ql)), key=lambda b: b[1] if b else 0)
        if best and best[1] >= 90:
            p = pls[best[2]]
            return f'the playlist {p["name"]}', encore.sub("getPlaylist", id=p["id"]).get("playlist", {}).get("entry", [])
    if re.search(r"\b(liked|favourite|starred|loved) songs\b|^my likes?$", ql):
        return "your liked songs", encore.sub("getStarred2").get("starred2", {}).get("song", [])
    r = encore.sub("search3", query=q, songCount=40, artistCount=3, albumCount=0).get("searchResult3", {})
    songs, arts = r.get("song", []), r.get("artist", [])
    if arts and fuzz.ratio(arts[0]["name"].lower(), ql.replace("songs by ", "").replace(" songs", "")) >= 85:
        mine = [x for x in songs if arts[0]["name"].lower() in x.get("artist", "").lower()]
        if len(mine) < 5:
            full = encore.sub("search3", query=arts[0]["name"], songCount=60, artistCount=0, albumCount=0).get("searchResult3", {}).get("song", [])
            mine = [x for x in full if arts[0]["name"].lower() in x.get("artist", "").lower()]
        import random
        random.shuffle(mine)
        return f'songs by {arts[0]["name"]}', mine
    if not songs:
        songs = fuzzy_songs(q)
    if songs:
        return f'{songs[0]["title"]} by {songs[0].get("artist")}', songs[:1] + [x for x in songs[1:] if x.get("artist") == songs[0].get("artist")][:20]
    return None, []


def find_video(q):
    r = jellyfin.req("GET", "/Items", params=dict(searchTerm=q, Recursive="true", IncludeItemTypes="Movie,Video,Episode,Series", Limit=5))
    return (r or {}).get("Items", [])


def jf_sessions(kind=None):
    ss = [x for x in jellyfin.req("GET", "/Sessions") if x.get("SupportsRemoteControl") and x.get("DeviceId") != "jarvis-brain"]
    if kind:
        ss = [x for x in ss if device_kind(f'{x.get("DeviceName", "")} {x.get("Client", "")}'.lower()) == kind]
    return ss


@skill("play", [r"^(?:play|put on|start playing|start|listen to)\s+(?P<q>.+?)(?:\s+on\s+(?:the\s+|my\s+)?(?P<dev>ipad|tablet|phone|mobile|laptop|computer|pc|browser))?$"],
       ["play some music"], help="Play a song, artist, playlist, mood mix, liked songs or a video — optionally “on the iPad”", group="Music")
def play(s, text):
    q, kind = s.get("q", ""), device_kind(s.get("dev", ""))
    q = re.sub(r"^(?:me |us )?(?:something|anything|some(?: songs?| music| tracks?)?|a (?:song|track)|songs?|music|tracks?)(?: (?:by|from|of))?\s+", "", q).strip()
    q = re.sub(r"\s+(?:songs?|music|tracks?)$", "", q).strip() if not re.search(r"\bliked\b", q) else q
    video = bool(re.search(r"\b(video|movie|film|episode|show)\b", q))
    q = re.sub(r"\b(the )?(video|movie|film|episode|show|song)\b", "", q).strip()
    if not video:
        label, songs = find_songs(q)
        if songs:
            here = CLIENT.get().get("kind")
            if len(songs) < 5:   # one song asked for: keep the music going like a radio (same artist first, then the rest of the library)
                import random as _r
                idx = song_index()
                have = {x["id"] for x in songs}
                art = (songs[0].get("artist") or "").lower()
                same = [x for x in idx if x["id"] not in have and art and art.split(",")[0].strip() in (x.get("artist") or "").lower()]
                rest = [x for x in idx if x["id"] not in have and x not in same]
                _r.shuffle(same); _r.shuffle(rest)
                songs = songs + same[:10] + rest[:30]
            slim = [dict(id=x["id"], title=x.get("title"), artist=x.get("artist"), albumId=x.get("albumId"), duration=x.get("duration")) for x in songs[:100]]
            listing = L(f"Playing {label}", [dict(title=x["title"], sub=x.get("artist", "")) for x in songs[:8]])
            if kind and kind != here:
                from . import devices
                did, dev = devices.find(kind, "music.play")
                if did and not pick_player(players(), kind):
                    return dict(native=dict(action="music.play", args=dict(songs=slim, i=0), kind=kind), after="music", ctx=dict(label=label, kind=kind), card=listing)
                d = pick_player(players(), kind)
                if d:
                    encore.post("/api/connect/cmd", dict(to=d["id"], cmd="play", args=dict(songs=songs[:100], i=0), **{"from": "jarvis"}))
                    return dict(say=f'{sure()} Playing {label} on your {kind}.', card=listing)
                return dict(say=f"Encore isn't open on your {kind}, so I'll play {label} here.", player=dict(cmd="play", songs=slim, label=label), card=listing)
            return dict(say=f"{sure()} Playing {label}.", player=dict(cmd="play", songs=slim, label=label), card=listing)
    items = find_video(q)
    if items:
        v = items[0]
        ss = jf_sessions(kind)
        if not ss:
            return dict(say=f'I found {v["Name"]}, but Reel isn\'t open on {"your " + kind if kind else "any device"}. Open the Jellyfin app and ask again.',
                        card=L("Found in Reel", [dict(title=i["Name"], sub=i.get("Type", "")) for i in items]))
        jellyfin.req("POST", f'/Sessions/{ss[0]["Id"]}/Playing', params=dict(playCommand="PlayNow", itemIds=v["Id"]))
        return dict(say=f'Playing {v["Name"]} on {ss[0].get("DeviceName")}.')
    return dict(say=f"I couldn't find {q} in your music or videos.", miss=True)


def control(cmd, text):
    kind = device_kind(text)
    c = CLIENT.get()
    if not kind and c.get("song"):          # Jarvis' own player on this device
        return dict(local=cmd)
    devs = [d for d in players() if (d.get("state") or {}).get("song")]
    d = pick_player(devs, kind) if devs else None
    vids = [x for x in jf_sessions(kind) if x.get("NowPlayingItem")]
    if d:
        encore.post("/api/connect/cmd", dict(to=d["id"], cmd=cmd, args={}, **{"from": "jarvis"}))
        return d["name"]
    if vids:
        m = {"pause": "Pause", "resume": "Unpause", "toggle": "PlayPause", "next": "NextTrack", "prev": "PreviousTrack"}[cmd]
        jellyfin.req("POST", f'/Sessions/{vids[0]["Id"]}/Playing/{m}')
        return vids[0].get("DeviceName")
    return None


for _name, _cmd, _rx, _ex, _say in (
        ("pause", "pause", [r"^(pause|stop)( the)?( music| song| video| playing)?\b", r"^(pause|stop) it\b"], ["pause"], "Paused"),
        ("resume", "resume", [r"^(resume|continue|unpause|play again|keep playing)\b"], ["resume"], "Resumed"),
        ("next", "next", [r"^(next|skip)( song| track| this| it| one)?\b", r"\bplay (the )?next\b"], ["next song"], "Skipped"),
        ("previous", "prev", [r"^(previous|go back|last song|back)( song| track)?\b"], ["previous song"], "Going back")):
    def _mk(cmd, say):
        def fn(s, text):
            where = control(cmd, text)
            if isinstance(where, dict):
                return dict(say="" if cmd in ("next", "prev") else say + ".", player=dict(cmd=where["local"]))
            return dict(say=f"{say} on {where}." if where else "Nothing is playing.")
        return fn
    skill(_name, _rx, _ex, help=None, group="Music")(_mk(_cmd, _say))


ORDINAL = {"first": 1, "1st": 1, "one": 1, "second": 2, "2nd": 2, "two": 2, "third": 3, "3rd": 3, "three": 3, "fourth": 4, "4th": 4,
           "four": 4, "fifth": 5, "5th": 5, "five": 5}


@skill("play_top", [r"\bplay (?:my |the )?(?:(?P<o>first|second|third|fourth|fifth|\d+(?:st|nd|rd|th)?|one|two|three|four|five) )?(?:top|most played|favourite|number one) (?:song|track)s?\b(?: (?:number|no) (?P<n>\d+))?",
                    r"\bplay (?:the )?(?P<o>first|second|third|fourth|fifth|\d+(?:st|nd|rd|th)?) (?:song|one|track)? ?(?:from|of|in) (?:my )?(?:top|most played|stats)"],
       ["play my top song"], help="“play my top song”, “play the 2nd top song this week”", group="Music", priority=1)
def play_top(s, text):
    o = (s.get("o") or s.get("n") or "1").lower()
    n = ORDINAL.get(o) or int(re.sub(r"\D", "", o) or 1)
    rng, words = span(text)
    top = stats(rng).get("top_songs") or []
    if len(top) < n:
        return dict(say=f"You don't have {n} top songs {words} yet.")
    t = top[n - 1]
    return play(dict(q=f'{t["title"]}', dev=s.get("dev", "")), f'play {t["title"]}')


@skill("find_music", [r"^(?:can you |could you |please |jarvis )*(?:search|look|find|look up|check)(?: for)?(?: me)? (?:the |a |my )?(?:song |track |video |movie )?(?P<q>.+?) (?P<k>songs?|tracks?|music|videos?|movies?|films?)(?: in my (?:music|library|songs|videos))?$",
                      r"^(?:can you |could you |please )*(?:search|look|find)(?: for)? (?P<q>.+?) in my (?P<k>music|library|songs|videos)$",
                      r"^do i have (?:the |a |any )?(?:song |songs |video |movie )?(?P<q>.+?) (?P<k>songs?|videos?|movies?)(?: in my (?:music|library))?$"],
       ["search for dhun laagi song", "do i have kesariya"], help="Search your music (or videos) and show what matches; then “play the first one”", group="Music", priority=1)
def find_music(s, text):
    q = re.sub(r"^(?:the|a|my|some)\s+", "", s.get("q", "").strip())
    k = (s.get("k") or "").lower()
    if re.match(r"(video|movie|film)", k):
        vids = find_video(q)
        if not vids:
            return dict(say=f"I couldn't find a video called {q}.")
        items = [dict(title=v["Name"], sub=str(v.get("ProductionYear", "")), play=dict(kind="video", q=v["Name"])) for v in vids]
        return dict(say=f"I found {len(items)} video{'s' if len(items) > 1 else ''}. The first is {items[0]['title']}. Shall I play it?",
                    card=dict(type="list", title="Videos", items=items))
    r = encore.sub("search3", query=q, songCount=10, artistCount=0, albumCount=0).get("searchResult3", {}).get("song", []) or fuzzy_songs(q, limit=10, floor=70)
    if not r:
        return dict(say=f"Nothing called {q} in your music, sir. Weekly discovery can fetch new songs if you ask me to find new music.")
    items = [dict(title=x["title"], sub=x.get("artist", ""), play=dict(kind="song")) for x in r[:10]]
    first = f'{r[0]["title"]} by {r[0].get("artist")}'
    more = f" and {len(items) - 1} more" if len(items) > 1 else ""
    return dict(say=f"Found {first}{more}. Say play the first one, or tap play.", card=dict(type="list", title=f"Songs matching {q}", items=items))


@skill("like", [r"^(like|love|heart|save)( this| the| current)?( song| track)?$", r"\bi (like|love) this( song)?\b"], ["like this song"],
       help="Like the song that's playing", group="Music")
def like(s, text):
    loc = CLIENT.get().get("song")
    if loc:
        encore.post("/api/star", dict(id=loc["id"], on=True))
        return dict(say=f'Liked {loc.get("title")}.')
    devs = [d for d in players() if (d.get("state") or {}).get("song")]
    d = pick_player(devs) if devs else None
    if not d:
        return dict(say="Nothing is playing.")
    encore.post("/api/star", dict(id=d["state"]["song"]["id"], on=True))
    return dict(say=f'Liked {d["state"]["song"]["title"]}.')


@skill("playlists", [r"\b(list|show|what are|which)\b.*\bplaylists?\b", r"^(my )?playlists$"], ["show my playlists"], help="List playlists; “what's in <playlist>”", group="Music")
def playlists(s, text):
    pls = encore.sub("getPlaylists").get("playlists", {}).get("playlist", [])
    return dict(say=f"You have {len(pls)} playlists.", card=L("Playlists", [dict(title=p["name"], sub=f'{p.get("songCount", 0)} songs', play=dict(kind="query", q=p["name"])) for p in pls]))


@skill("playlist_songs", [r"\b(what is in|songs in|list songs in|show songs in|what songs are in)\s+(?:the\s+|my\s+)?(?P<q>.+?)(?:\s+playlist|\s+mix)?$"], [],
       help=None, group="Music", priority=1)
def playlist_songs(s, text):
    label, songs = find_songs(s["q"])
    if not songs:
        return dict(say=f'I couldn\'t find {s["q"]}.')
    return dict(say=f"{label.capitalize()} has {len(songs)} songs.", card=L(label.capitalize(), [dict(title=x["title"], sub=x.get("artist", "")) for x in songs[:60]]))


@skill("discover", [r"\b(discover|discovery|new songs|new music|fresh songs)\b"], ["what new songs did you find this week"], help="This week's discovered songs", group="Music")
def discover(s, text):
    d = encore.get("/api/discover")
    wk = d.get("last_week")
    items = [x for x in d.get("items", []) if x.get("week") == wk and x.get("status") in ("added", "kept")]
    r = d.get("route", {})
    route = "WARP" if r.get("warp") else "the phone" if r.get("phone") else "no route"
    return dict(say=f"Last discovery ({wk}) added {len(items)} new songs. Downloads currently go through {route}.",
                card=L(f"Discovered {wk}", [dict(title=x["title"], sub=f'{x["artist"]} · {x.get("category") or ""}') for x in items[:60]]))


# ======================= VIDEO (Reel) =======================
@skill("videos", [r"\b(list|show|what|which|all)\b.*\b(videos?|movies?|films?)\b", r"^(my )?(videos|movies)$"],
       ["list all videos", "what movies do i have"], help="List your videos (all, new, Google Drive)", group="Video")
@skill("videos_new", [r"\b(new|latest|recent|recently added)\b.*\b(videos?|movies?|films?)\b"], [], group="Video")
def videos(s, text):
    params = dict(Recursive="true", IncludeItemTypes="Movie,Video,Episode", Fields="DateCreated", Limit=60)
    title = "Videos"
    if re.search(r"\b(new|latest|recent|recently)\b", text):
        params.update(SortBy="DateCreated", SortOrder="Descending", Limit=20)
        title = "Recently added videos"
    else:
        params.update(SortBy="SortName")
    if "drive" in text:
        libs = jellyfin.req("GET", "/Library/MediaFolders").get("Items", [])
        drive = [l for l in libs if "drive" in l["Name"].lower()]
        if drive:
            params["ParentId"] = drive[0]["Id"]
            title = "Google Drive videos"
    r = jellyfin.req("GET", "/Items", params=params)
    items = r.get("Items", [])
    return dict(say=f'You have {r.get("TotalRecordCount", len(items))} videos' + (" there." if "drive" in text else " in Reel."),
                card=L(title, [dict(title=i["Name"], sub=i.get("Type", ""), play=dict(kind="video", q=i["Name"])) for i in items]))


@skill("download_clip", [r"\bdownload\b.*\b(link|url|video)\b.*\b(clipboard|copied|clip)\b", r"\bdownload (the |this |my )?(copied|clipboard) (link|url|video)\b",
                         r"^download (it|that|this)$"], ["download the link from my clipboard"], help="Download the link you last copied (Clipvault) into Reel", group="Video")
def download_clip(s, text):
    clips = clipvault.get("/api/clips").get("clips", [])
    link = next((c.get("text") for c in clips if re.match(r"https?://\S+$", (c.get("text") or "").strip())), None)
    if not link:
        return dict(say="I couldn't find a link in your recent clips.")
    dest = "drive" if "drive" in text else "videos"
    reeladd.req("POST", "/api/add", json=dict(url=link.strip(), dest=dest))
    return dict(say=f"Downloading it to {'Google Drive' if dest == 'drive' else 'Reel'}. I'll show progress if you ask for download status.", card=L("Download started", [dict(title=link[:80])]))


@skill("download_status", [r"\b(download|downloads|downloading)\b.*\b(status|progress|done|finished|ready|going)\b", r"\bhow are (my )?downloads\b",
                           r"^(download|downloads) status$"], ["download status"], help="Progress of Reel downloads", group="Video")
def download_status(s, text):
    jobs = reeladd.req("GET", "/api/jobs")[:15]
    if not jobs:
        return dict(say="No downloads.")
    busy = [j for j in jobs if j["status"] in ("queued", "downloading", "moving")]
    say = f"{len(busy)} downloads running." if busy else f'All done. Last one: {jobs[0]["title"]}, {jobs[0]["status"]}.'
    return dict(say=say, card=L("Downloads", [dict(title=j["title"], sub=j["status"] + (f' {j.get("progress", 0):.0f}%' if j["status"] == "downloading" and j.get("progress") else "")) for j in jobs]))


# ======================= CLIPVAULT =======================
@skill("clipvault_status", [r"\bclip ?vault\b.*\b(up|running|working|active|online|alive|ok|status|down)\b", r"\b(is|status of) (my )?clip ?vault\b"],
       ["is clipvault running"], help="Is Clipvault up, which devices are connected", group="Clipvault")
def clipvault_status(s, text):
    if not clipvault.healthy():
        return dict(say="Clipvault is down.", card=dict(type="status", title="Clipvault", rows=[dict(name="Server", ok=False)]))
    d = clipvault.get("/api/clips")
    devs = d.get("devices") or []
    names = [devname(x.get("name", x) if isinstance(x, dict) else x) for x in devs]
    return dict(say=f"Clipvault is running. Connected right now: {', '.join(names) if names else 'no devices'}.",
                card=dict(type="status", title="Clipvault", rows=[dict(name="Server", ok=True)] + [dict(name=n, ok=True) for n in names]))


@skill("last_clip", [r"\b(last|latest|recent)\b.*\b(clip|copied|copy|clipboard)\b", r"\bwhat (did i|have i) copied?\b", r"\bmy clipboard\b",
                     r"\b(did i|have i) (receive|get|got)\b.*\b(today|clip|clips)\b", r"\bclips today\b"],
       ["what did i copy last", "did i receive anything today"], help="Latest clips and what you received today", group="Clipvault")
def last_clip(s, text):
    clips = [c for c in clipvault.get("/api/clips").get("clips", []) if c.get("target") != "releases" and not str(c.get("device", "")).endswith("release")]
    if not clips:
        return dict(say="Your clipboard history is empty.")
    today = datetime.now(TZ).replace(hour=0, minute=0, second=0).timestamp() * 1000
    tod = [c for c in clips if (c.get("created_at") or 0) >= today]
    c = clips[0]
    what = (c.get("text") if c.get("kind") == "text" else f'the file {c.get("filename")}' if c.get("filename") else c.get("kind") or "a file")[:120]
    items = [dict(title=(x.get("text") if x.get("kind") == "text" else x.get("filename") or x.get("kind") or "")[:90], sub=f'{devname(x.get("device", ""))} · {ago((x.get("created_at") or 0) / 1000)}') for x in clips[:12]]
    return dict(say=f'You received {len(tod)} clips today. The latest is from {devname(c.get("device"))}: {what}', card=L("Clipboard", items))


@skill("send_clip", [r"^(?:send|share|copy)\s+(?P<t>.+?)\s+to\s+(?:the\s+|my\s+)?(?P<dev>ipad|tablet|phone|mobile|laptop|computer|pc|all( devices)?|everyone|everything)$"],
       [], help="Send text to a device: “send buy milk to my phone”", group="Clipvault")
def send_clip(s, text):
    kind = device_kind(s["dev"])
    devs = [x.get("name", x) if isinstance(x, dict) else x for x in (clipvault.get("/api/clips").get("devices") or [])]
    target = next((n for n in devs if device_kind(n.lower()) == kind or (kind == "phone" and re.search(r"android|📱", n.lower()))), "") if kind else ""
    clipvault.send_text(s["t"], target)
    return dict(say=f'{sure()} Sent to your {devname(target)}.' if target else f"{sure()} Sent to all your devices.")


@skill("vault_check", [r"\b(?:is|do i have|have i saved|did i save|is there)\s+(?:a\s+|an\s+|my\s+|the\s+)?(?P<q>.+?)\s+(?:stored |saved |kept )?(?:in|inside) (?:my |the )?vault\b",
                       r"\b(?:search|check) (?:my |the )?vault for (?P<q>.+)$"], [], help="Is something stored in your vault (checked on this device; secrets never spoken)", group="Clipvault")
def vault_check(s, text):
    return dict(say="", card=dict(type="vault", q=s["q"]))


# ======================= DEVICES / SERVER =======================
def peers():
    st = tailscale_status()
    out = []
    for p in (st.get("Peer") or {}).values():
        os_ = (p.get("OS") or "").lower()
        kind = "phone" if os_ == "android" else "laptop" if os_ == "windows" else "ipad" if os_ == "ios" else None
        name = {"phone": "Phone", "ipad": "iPad", "laptop": "Laptop"}.get(kind) or ("Server helper " + p.get("HostName", "") if (p.get("HostName") or "").startswith("vm-") else p.get("HostName"))
        out.append(dict(name=name, kind=kind, online=p.get("Online"), direct=bool(p.get("CurAddr")), last=p.get("LastSeen"), exit=p.get("ExitNodeOption")))
    return out


@skill("device_link", [r"\b(phone|ipad|tablet)\b.*\b(connected|linked|paired|talking)\b.*\b(to|with)\b.*\b(laptop|computer|pc)\b",
                       r"\b(laptop|computer|pc)\b.*\b(connected|linked)\b.*\b(to|with)\b.*\b(phone|ipad)\b"],
       ["is my phone connected to my laptop"], help="Are two devices connected (Tailscale / DevCon)", group="Devices")
def device_link(s, text):
    kinds = [k for k in ("phone", "ipad", "laptop") if re.search({"phone": r"\bphone\b", "ipad": r"\b(ipad|tablet)\b", "laptop": r"\b(laptop|computer|pc)\b"}[k], text)]
    ps = {p["kind"]: p for p in peers() if p["kind"]}
    a, b = (ps.get(k) for k in kinds[:2])
    if not a or not b:
        return dict(say="I can't see one of those devices on Tailscale.")
    if a["online"] and b["online"]:
        return dict(say=f"Yes. Your {kinds[0]} and {kinds[1]} are both online on Tailscale, so DevCon can connect them.")
    off = [k for k, p in zip(kinds, (a, b)) if not p["online"]]
    return dict(say=f"No. Your {' and '.join(off)} {'is' if len(off) == 1 else 'are'} offline.")


@skill("devices", [r"\b(which|what|my|all)\b.*\bdevices?\b.*\b(online|connected|on)\b", r"\bis (my )?(?P<dev>phone|ipad|tablet|laptop|computer|pc) (online|on|connected|awake|reachable)\b",
                   r"^devices( status)?$"], ["which devices are online"], help="Which of your devices are online", group="Devices")
def devices(s, text):
    ps = peers()
    rows = [dict(name=p["name"], ok=bool(p["online"]), sub=("direct" if p["direct"] else "relay") if p["online"] else "offline") for p in ps]
    kind = device_kind(s.get("dev", ""))
    if kind:
        p = next((x for x in ps if x["kind"] == kind), None)
        if not p:
            return dict(say=f"I can't find your {kind} on Tailscale.")
        return dict(say=f'Your {kind} is {"online" if p["online"] else "offline"}.', card=dict(type="status", title="Devices", rows=rows))
    on = [p["name"] for p in ps if p["online"]]
    return dict(say=f"{len(on)} devices online: {', '.join(on)}.", card=dict(type="status", title="Devices", rows=rows))


def mem():
    m = {}
    for line in open("/proc/meminfo"):
        k, v = line.split(":")
        m[k] = int(v.split()[0]) * 1024
    return m


@skill("server_health", [r"\b(server|vm|oracle)\b.*\b(health|status|load|ok|doing|cpu|ram|memory|disk)\b", r"\b(cpu|ram|memory) (usage|load|use)\b",
                         r"\bhow is (the |my )?server\b"], ["how is the server doing"], help="Server CPU, memory, disk", group="Server")
def server_health(s, text):
    l1, l5, _ = (float(x) for x in open("/proc/loadavg").read().split()[:3])
    cpus = os.cpu_count() or 4
    m = mem()
    used = (m["MemTotal"] - m["MemAvailable"]) / m["MemTotal"]
    du = shutil.disk_usage("/storage")
    up = float(open("/proc/uptime").read().split()[0])
    tiles = [dict(label="CPU", value=f"{min(100, l1 / cpus * 100):.0f}%"), dict(label="Memory", value=f"{used * 100:.0f}% of {m['MemTotal'] / 2**30:.0f} GB"),
             dict(label="Disk free", value=f"{du.free / 2**30:.0f} GB"), dict(label="Up", value=f"{up / 86400:.1f} days")]
    mood = "fine" if l5 < cpus * 0.8 and used < 0.9 else "busy"
    return dict(say=f"The server is {mood}: CPU {min(100, l1 / cpus * 100):.0f} percent, memory {used * 100:.0f} percent used, {du.free / 2**30:.0f} gigabytes free.",
                card=dict(type="stats", title="Server", tiles=tiles))


APP_ALIASES = {"music": "encore", "reel": "reel", "video": "reel", "jellyfin": "reel", "clip vault": "clipvault", "n8n": "n8n", "social": "n8n",
               "jupyter": "jupyter", "storage": "storage", "samba": "storage", "sideload": "sideload", "atvloadly": "sideload", "resume": "resume"}


def all_apps():
    out = []
    for a in coolify("GET", "/applications"):
        out.append(dict(uuid=a["uuid"], name=a["name"], status=a.get("status", ""), type="applications"))
    for sv in coolify("GET", "/services"):
        out.append(dict(uuid=sv["uuid"], name=sv["name"], status=sv.get("status", ""), type="services"))
    return out


def find_app(q):
    q = APP_ALIASES.get(q.strip(), q.strip())
    apps = all_apps()
    best = process.extractOne(q, [a["name"].lower() for a in apps], scorer=fuzz.WRatio, processor=P)
    return apps[best[2]] if best and best[1] >= 70 else None


@skill("apps_status", [r"\b(all|my) (apps|services|projects)\b", r"\bis everything (running|up|ok|working)\b",
                       r"\bis (my |the )?(?P<app>[a-z0-9 ]+?) (app |server |service )?(running|up|down|working|online|alive|ok)\b"],
       ["are all my apps running"], help="Is an app running (Encore, Reel, Clipvault, n8n, Jupyter…) or all of them", group="Server")
def apps_status(s, text):
    q = s.get("app")
    if q and q not in ("everything", "all", "it"):
        if q in ("clipvault", "clip vault"):
            return clipvault_status(s, text)
        a = find_app(q)
        if not a:
            return dict(say=f"I don't know an app called {q}.")
        ok = a["status"].startswith("running")
        nice = a["status"].replace("running:healthy", "running and healthy").replace(":unknown", "").replace(":unhealthy", " but unhealthy").replace("exited", "stopped") or "unknown"
        return dict(say=f'{a["name"].capitalize()} is {nice}.', card=dict(type="status", title="App", rows=[dict(name=a["name"], ok=ok, sub=a["status"])]))
    apps = all_apps()
    bad = [a["name"] + (" (up but unhealthy)" if a["status"].startswith("degraded") else "") for a in apps if not a["status"].startswith("running")]
    rows = [dict(name=a["name"], ok=a["status"].startswith("running"), sub=a["status"]) for a in apps]
    return dict(say="Everything is running." if not bad else f"{len(bad)} not fully running: {', '.join(bad)}.", card=dict(type="status", title="Apps", rows=rows))


@skill("restart_app", [r"^(?:restart|reboot|redeploy|deploy)\s+(?:the\s+|my\s+)?(?P<app>[a-z0-9 ]+?)(?:\s+app|\s+server)?$"], [],
       confirm=lambda s: f'Restart {s.get("app")}? Say yes to confirm.', help="Restart or redeploy an app (asks first)", group="Server")
def restart_app(s, text):
    a = find_app(s["app"])
    if not a:
        return dict(say=f'I don\'t know an app called {s["app"]}.')
    if "deploy" in text and a["type"] == "applications":
        coolify("POST", "/deploy", dict(uuid=a["uuid"], force=False))
        return dict(say=f'Deploying {a["name"]}. It takes a few minutes.')
    coolify("POST", f'/{a["type"]}/{a["uuid"]}/restart')
    return dict(say=f'Restarting {a["name"]}.')


@skill("storage", [r"\b(free|empty|left|remaining)\b.*\b(space|storage|disk)\b", r"\b(space|storage|disk)\b.*\b(left|free|remaining)\b",
                   r"\b(recent|latest|last) (downloads|files)\b"], ["how much storage is left"], help="Free space and latest files on your drive (Z:)", group="Server")
def storage(s, text):
    du = shutil.disk_usage("/storage")
    files = []
    for root, _, fs in os.walk("/storage"):
        for f in fs:
            p = os.path.join(root, f)
            try:
                files.append((os.path.getmtime(p), os.path.relpath(p, "/storage"), os.path.getsize(p)))
            except OSError:
                pass
    files.sort(reverse=True)
    items = [dict(title=n, sub=f"{sz / 2**20:.1f} MB · {ago(t)}") for t, n, sz in files[:12]]
    return dict(say=f"{du.free / 2**30:.0f} gigabytes free of {du.total / 2**30:.0f}.", card=L("Latest files on your drive", items))


# ======================= GENERAL =======================
@skill("time", [r"\bwhat (is the )?time\b", r"^time$", r"\bwhat time is it\b"], ["what time is it"], help="Time and date", group="General")
def now_time(s, text):
    n = datetime.now(TZ)
    return dict(say=f"It's {n.strftime('%-I:%M %p')}.")


@skill("date", [r"\bwhat (is )?(the |today's )?(date|day)\b", r"\bwhat day is (it|today)\b"], ["what is the date"], help=None, group="General")
def date(s, text):
    return dict(say=datetime.now(TZ).strftime("Today is %A, %-d %B."))


UNITS = {"second": 1, "sec": 1, "minute": 60, "min": 60, "hour": 3600}


@skill("timer", [r"\b(?:set |start )?(?:a )?timer (?:for )?(?P<n>[\w ]+?) (?P<u>second|sec|minute|min|hour)s?\b(?: on (?:my |the )?(?:phone|ipad|laptop))?(?: (?:called|for|named|to) (?P<label>.+))?",
                 r"\b(?:remind me|tell me) in (?P<n>[\w ]+?) (?P<u>second|sec|minute|min|hour)s?(?: to (?P<label>.+))?"],
       [], help="Timers: “timer for 10 minutes”, “remind me in 5 minutes to call mom”", group="General")
def timer(s, text):
    n = number(s["n"])
    if not n:
        return dict(say="How long should the timer be?")
    secs = int(n * UNITS[s["u"]])
    label = s.get("label") or ""
    kind = device_kind(text)
    caps = CLIENT.get().get("caps") or []
    say_ = f'Timer set for {s["n"]} {s["u"]}{"s" if n != 1 else ""}{" to " + label if label else ""}.'
    if (kind and kind != CLIENT.get().get("kind")) or "timer.set" in caps:
        return dict(native=dict(action="timer.set", args=dict(seconds=secs, label=label or "Jarvis timer"), kind=None if not kind or kind == CLIENT.get().get("kind") else kind),
                    after="timer", ctx=dict(say=f"{sure()} {say_}"))
    return dict(say=f'Timer set for {s["n"]} {s["u"]}{"s" if n != 1 else ""}{" to " + label if label else ""}.', card=dict(type="timer", seconds=secs, label=label or f'{s["n"]} {s["u"]} timer'))


@skill("remember", [r"^(?:remember|note|make a note|write down|save a note)(?: that)?\s+(?P<t>.+)$"], [], help="Notes: “remember the wifi code is 1234”, “what did you remember”", group="General")
def remember(s, text):
    with db() as c:
        c.execute("insert into notes (text, at) values (?, ?)", (s["t"], time.time()))
    return dict(say=random.choice(["Noted.", "I'll remember that.", "Consider it remembered."]))


@skill("notes", [r"\bwhat (did|do) (i|you) (tell you to )?remember\b", r"\b(my|show|list|read) notes\b", r"^notes$"], ["what did you remember"], help=None, group="General")
def notes(s, text):
    rows = db().execute("select * from notes order by id desc limit 30").fetchall()
    if not rows:
        return dict(say="No notes yet.")
    return dict(say=f"You have {len(rows)} notes. Latest: {rows[0]['text']}.", card=L("Notes", [dict(title=r["text"], sub=ago(r["at"]), note=r["id"]) for r in rows]))


@skill("forget", [r"^(?:forget|delete) (?:the )?(?:last|latest) note$"], [], help=None, group="General")
def forget(s, text):
    with db() as c:
        c.execute("delete from notes where id = (select max(id) from notes)")
    return dict(say="Deleted the last note.")


@skill("help", [r"\bwhat can you do\b", r"^(help|commands)$", r"\bwhat (commands|things) (can i say|do you know)\b"], ["what can you do"], help=None, group="General")
def help_(s, text):
    return dict(say="Here's what I can do without AI. For anything else I'll ask before using AI.", card=dict(type="help", groups=catalog()))


@skill("history", [r"^what (did|have) i (asked|ask|said)( you)?( today| before| so far)?$", r"^(show )?(my )?history$"], [], help=None, group="General")
def history(s, text):
    rows = db().execute("select * from history order by id desc limit 20").fetchall()
    return dict(say=f"Your last {len(rows)} requests.", card=L("History", [dict(title=r["said"], sub=f'{r["skill"] or "not understood"} · {ago(r["at"])}') for r in rows]))


@skill("hello", [r"^(hello|hi|hey|good (morning|afternoon|evening)|yo)( there)?$", r"^(are you there|you there|wake up)$"], [], group="General")
def hello(s, text):
    h = datetime.now(TZ).hour
    return dict(say=("Good morning" if h < 12 else "Good afternoon" if h < 18 else "Good evening") + ". What can I do for you?")


@skill("thanks", [r"^(thanks|thank you|cheers|great|nice|good job|awesome)( jarvis)?$"], [], group="General")
def thanks(s, text):
    return dict(say="Anytime.")


# ======================= AI SETTINGS (by voice) =======================
from . import llm


@skill("use_model", [r"^(?:use|switch to|change to|talk with|change (?:the )?(?:ai|model) to)\s+(?P<p>[a-z0-9 .-]+?)(?:\s+(?:ai|model|from now on))?$"], [],
       help="Switch AI: “use Gemini”, “switch to Groq”, “use offline”", group="AI")
def use_model(s, text):
    want = s["p"].strip()
    ps = llm.load()
    if re.search(r"\b(offline|local|yourself|no ai)\b", want):
        return dict(say="Using only my offline brain. I'll still ask before any online AI.", ai_prefer="local")
    best = process.extractOne(want, [p["name"] for p in ps], scorer=fuzz.WRatio, processor=P)
    if not best or best[1] < 70:
        return dict(say=f"I don't have {want} set up. Add it in Settings.")
    p = ps[best[2]]
    if p["kind"] == "openai" and not p.get("key"):
        return dict(say=f'{p["name"]} needs an API key first. Add it in Settings.')
    return dict(say=f'{sure()} Using {p["name"]}{" with " + p["model"] if p.get("model") else ""} for online questions.', ai_prefer=p["id"])


@skill("which_model", [r"\b(which|what) (ai|model|brain)\b.*\b(using|use|are you)\b", r"\bwho (made|powers) you\b"], [], help=None, group="AI")
def which_model(s, text):
    ps = [p for p in llm.load() if p.get("enabled")]
    names = ", ".join(p["name"] + (f' ({p["model"]})' if p.get("model") else "") for p in ps)
    return dict(say=f"Offline I use my own small model on your server. Online, when you allow it, in this order: {names}.")
