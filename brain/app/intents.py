"""The structured answer every model (offline or online) gives: one intent from a fixed list + its details.
Code turns it into a sentence Jarvis' offline skills understand, so a small model can't invent commands."""
PERIOD = {"today": "today", "week": "this week", "month": "this month", "year": "this year", "all": "of all time", "none": ""}
TEMPLATES = {
    "top_songs": "what are my top songs {period}", "top_artists": "who are my top artists {period}",
    "listening_time": "how much music did i listen to {period}", "most_skipped": "what songs do i skip the most {period}",
    "now_playing": "what is playing", "play": "play {q}{on_dev}", "pause": "pause", "resume": "resume", "next": "next song",
    "previous": "previous song", "find_music": "search for {q} song", "find_video": "search for {q} video", "find": "do i have {q}", "like": "like this song", "playlists": "show my playlists", "playlist_songs": "what is in {q}",
    "discover": "what new songs did you find", "videos": "list all videos", "videos_new": "recently added videos",
    "play_video": "play the video {q}{on_dev}", "download_clip": "download the link from my clipboard", "download_status": "download status",
    "clipvault_status": "is clipvault running", "last_clip": "what did i copy last", "send_clip": "send {text} to my {dev}",
    "vault_check": "is {q} in my vault", "device_link": "is my {dev} connected to my laptop", "devices": "which devices are online",
    "device_online": "is my {dev} online", "server_health": "how is the server doing", "apps_status": "is {q} running",
    "all_apps": "are all my apps running", "restart_app": "restart {q}", "storage": "how much storage is left",
    "time": "what time is it", "date": "what is the date", "timer": "set a timer for {n} {unit}", "remember": "remember {text}",
    "notes": "what did you remember", "help": "what can you do", "use_model": "use {q}",
    "calendar": "what is on my calendar {q}", "calendar_add": "add {text} {q} to my calendar", "alarm": "set an alarm for {q}{on_dev}",
    "reminder": "remind me to {text} {q}", "call": "call {q}", "sms": "text {q} {text}", "open_app": "open {q}{on_dev}",
    "volume": "volume {q}{on_dev}", "battery": "battery of my {dev}", "flashlight": "turn {q} the flashlight", "lock": "lock my laptop",
}
INTENTS = list(TEMPLATES) + ["chat", "cloud"]
SCHEMA = {
    "type": "object",
    "properties": {
        "intent": {"type": "string", "enum": INTENTS},
        "q": {"type": "string"},
        "dev": {"type": "string", "enum": ["none", "phone", "ipad", "laptop"]},
        "period": {"type": "string", "enum": list(PERIOD)},
        "text": {"type": "string"},
        "n": {"type": "number"},
        "unit": {"type": "string", "enum": ["seconds", "minutes", "hours"]},
        "reply": {"type": "string"},
    },
    "required": ["intent", "q", "dev", "period", "text", "n", "unit", "reply"],
}

GUIDE = """Pick ONE intent for the owner's LAST message, using the conversation for context ("it", "that one", "the second one", "what about this month").
Intents: top_songs, top_artists, listening_time, most_skipped (music stats; period = today|week|month|year|all), now_playing,
play (q = song / artist / playlist / mood mix like party, chill, romantic, sad, workout / "liked songs"; dev = where), pause, resume, next, previous, like,
playlists, playlist_songs (q = playlist), discover (newly found songs), videos, videos_new, play_video (q = title), download_clip, download_status,
clipvault_status, last_clip, send_clip (text + dev), vault_check (q = thing), device_link (dev), devices, device_online (dev),
server_health (cpu, ram, disk, temperature), apps_status (q = app: encore/music, reel/video, clipvault, jupyter, n8n), all_apps, restart_app (q),
storage, time, date, timer (n + unit), remember (text), notes, help, use_model (q = provider),
calendar (q = today/tomorrow/this week/a weekday), calendar_add (text = what, q = when e.g. "tomorrow at 5 pm"), alarm (q = time e.g. "6:30 am tomorrow"),
reminder (text = what, q = when), call (q = name or number), sms (q = name, text = message), open_app (q = app name, dev), volume (q = up/down/mute/a number),
battery (dev), flashlight (q = on/off), lock (laptop),
chat = small talk or simple facts you are sure of -> write ONE short spoken sentence (max 25 words) in reply,
cloud = needs the internet, live data, long explanations, or you are unsure.
Unused fields: q "", text "", dev "none", period "none", n 0, unit "minutes", reply "".
Examples:
"put on something by arijit" -> {"intent":"play","q":"arijit singh","dev":"none"}
"throw some party vibes on my ipad" -> {"intent":"play","q":"party","dev":"ipad"}
"which tune have i played the most" -> {"intent":"top_songs","period":"month"}
then "what about the singer" -> {"intent":"top_artists","period":"month"}
"i'm feeling low" -> {"intent":"play","q":"sad"} or chat with a kind reply
"is my music app alive" -> {"intent":"apps_status","q":"encore"}
"note down that the car service is on friday" -> {"intent":"remember","text":"the car service is on friday"}
"wake me in 20 min" -> {"intent":"timer","n":20,"unit":"minutes"}
"get me up at half past six" -> {"intent":"alarm","q":"6:30 am"}
"any meetings tomorrow?" -> {"intent":"calendar","q":"tomorrow"}
"ring my mom" -> {"intent":"call","q":"mom"}
"how are you" -> {"intent":"chat","reply":"Running smoothly, sir. How can I help?"}
"who won the 2011 cricket world cup" -> {"intent":"chat","reply":"India won the 2011 Cricket World Cup."}
"what's the weather in Berlin tomorrow" -> {"intent":"cloud"}"""


def to_command(d: dict) -> str | None:
    """Intent JSON -> a sentence for the offline skills (None for chat/cloud)."""
    it = d.get("intent")
    if it not in TEMPLATES:
        return None
    dev = d.get("dev") if d.get("dev") in ("phone", "ipad", "laptop") else ""
    if it == "devices" and dev:
        it = "device_online"
    n = d.get("n") or 0
    s = TEMPLATES[it].format(period=PERIOD.get(d.get("period") or "none", ""), q=(d.get("q") or "").strip(), text=(d.get("text") or "").strip(),
                             dev=dev or "phone", on_dev=f" on the {dev}" if dev else "", n=int(n) if float(n).is_integer() else n, unit=d.get("unit") or "minutes")
    return " ".join(s.split())
