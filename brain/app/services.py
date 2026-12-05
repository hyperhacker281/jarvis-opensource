"""Thin clients for the owner's projects. Jarvis joins each app's Docker network and talks to it directly."""
import json, os, socket, http.client, time, urllib.parse
import httpx

USER, PASSWORD = os.environ.get("OWNER_USER", ""), os.environ.get("OWNER_PASSWORD", "")
COOLIFY = os.environ.get("JARVIS_COOLIFY_API", "").rstrip("/")
COOLIFY_TOKEN = os.environ.get("COOLIFY_TOKEN", "")
T = httpx.Timeout(15.0, connect=5.0)


class Encore:
    base = os.environ.get("ENCORE_URL", "http://encore:8080")

    def __init__(self):
        self.c = httpx.Client(base_url=self.base, timeout=T)

    def _login(self):
        self.c.post("/api/login", json={"username": USER, "password": PASSWORD}).raise_for_status()

    def req(self, method, path, **kw):
        r = self.c.request(method, path, **kw)
        if r.status_code == 401:
            self._login()
            r = self.c.request(method, path, **kw)
        r.raise_for_status()
        return r.json()

    def get(self, path, **params):
        return self.req("GET", path, params=params)

    def post(self, path, body):
        return self.req("POST", path, json=body)

    def sub(self, method, **params):
        d = self.get(f"/api/sub/{method}", **params)
        return d.get("subsonic-response", d)


class Jellyfin:
    base = os.environ.get("JELLYFIN_URL", "http://jellyfin:8096")
    AUTH = 'MediaBrowser Client="Jarvis", Device="server", DeviceId="jarvis-brain", Version="1.0"'

    def __init__(self):
        self.c = httpx.Client(base_url=self.base, timeout=T)
        self.token, self.uid = None, None

    def _login(self):
        r = self.c.post("/Users/AuthenticateByName", json={"Username": USER, "Pw": PASSWORD}, headers={"Authorization": self.AUTH})
        r.raise_for_status()
        d = r.json()
        self.token, self.uid = d["AccessToken"], d["User"]["Id"]

    def req(self, method, path, **kw):
        if not self.token:
            self._login()
        h = {"Authorization": f'{self.AUTH}, Token="{self.token}"'}
        r = self.c.request(method, path, headers=h, **kw)
        if r.status_code == 401:
            self._login()
            h = {"Authorization": f'{self.AUTH}, Token="{self.token}"'}
            r = self.c.request(method, path, headers=h, **kw)
        r.raise_for_status()
        return r.json() if r.content else None


class Clipvault:
    base = os.environ.get("CLIPVAULT_URL", "http://clipvault:8080")
    H = {"X-Clipvault": "1", "X-Device": "Jarvis"}

    def __init__(self):
        self.c = httpx.Client(base_url=self.base, timeout=T, headers=self.H)

    def get(self, path):
        r = self.c.get(path)
        r.raise_for_status()
        return r.json()

    def send_text(self, text, target=""):
        h = {"Content-Type": "text/plain; charset=utf-8"}
        if target:
            h["X-Target"] = urllib.parse.quote(target)   # device names can be emoji (the phone is "📱")
        r = self.c.post("/api/clips", content=text.encode(), headers=h)
        r.raise_for_status()
        return r.json()

    def healthy(self):
        try:
            return self.c.get("/healthz", timeout=5).status_code == 200
        except Exception:
            return False


class ReelAdd:
    base = os.environ.get("REEL_ADD_URL", "http://get:8080")

    def __init__(self):
        self.c = httpx.Client(base_url=self.base, timeout=T)

    def req(self, method, path, **kw):
        r = self.c.request(method, path, **kw)
        if r.status_code == 401:
            self.c.post("/api/login", json={"user": USER, "password": PASSWORD}).raise_for_status()
            r = self.c.request(method, path, **kw)
        r.raise_for_status()
        return r.json()


def coolify(method, path, body=None):
    if not COOLIFY or not COOLIFY_TOKEN:
        raise RuntimeError("Coolify integration is not configured")
    r = httpx.request(method, COOLIFY + path, headers={"Authorization": f"Bearer {COOLIFY_TOKEN}"}, json=body, timeout=T)
    r.raise_for_status()
    return r.json()


def tailscale_status():
    """Tailscale peers from the host's tailscaled (socket mounted read-only)."""
    class Conn(http.client.HTTPConnection):
        def connect(self):
            self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            self.sock.settimeout(5)
            self.sock.connect("/var/run/tailscale/tailscaled.sock")
    c = Conn("local-tailscaled.sock")
    c.request("GET", "/localapi/v0/status", headers={"Host": "local-tailscaled.sock"})
    return json.loads(c.getresponse().read())


encore, jellyfin, clipvault, reeladd = Encore(), Jellyfin(), Clipvault(), ReelAdd()
