"""Jarvis apps that stay connected (Android service, Windows tray app): the brain can ask them to run device actions
(set an alarm on the phone, lock the laptop...) even when you're talking to Jarvis somewhere else. See docs/NATIVE.md."""
import asyncio, json, time, uuid

devices: dict = {}   # id -> {kind, name, caps, queue, seen}
waiting: dict = {}   # rid -> Future


async def stream(dev, kind, name, caps):
    q = asyncio.Queue()
    devices[dev] = dict(kind=kind, name=name[:40], caps=set(c for c in caps.split(",") if c), queue=q, seen=time.time())
    try:
        yield "retry: 3000\n\n"
        while True:
            try:
                rid, action, args = await asyncio.wait_for(q.get(), timeout=20)
                yield f"event: action\ndata: {json.dumps(dict(rid=rid, action=action, args=args))}\n\n"
            except asyncio.TimeoutError:
                devices[dev]["seen"] = time.time()
                yield ": ping\n\n"
    finally:
        if devices.get(dev, {}).get("queue") is q:
            devices.pop(dev, None)


def find(kind=None, action=None, exclude=None):
    """A connected app of that kind (phone/ipad/laptop) that can do `action`."""
    for i, d in devices.items():
        if i == exclude or (kind and d["kind"] != kind) or (action and action not in d["caps"]):
            continue
        return i, d
    return None, None


async def run(dev, action, args, timeout=20):
    d = devices.get(dev)
    if not d:
        raise RuntimeError("not connected")
    rid = uuid.uuid4().hex[:10]
    fut = asyncio.get_event_loop().create_future()
    waiting[rid] = fut
    await d["queue"].put((rid, action, args))
    try:
        return await asyncio.wait_for(fut, timeout)
    finally:
        waiting.pop(rid, None)


def result(rid, ok, data, error=None):
    fut = waiting.get(rid)
    if fut and not fut.done():
        fut.set_result(dict(ok=ok, data=data, error=error))


def public():
    return [dict(id=i, kind=d["kind"], name=d["name"], caps=sorted(d["caps"])) for i, d in devices.items()]
