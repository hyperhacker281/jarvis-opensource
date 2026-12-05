"""Phone settings by voice (owner's wish, 2026-11-17): Wi-Fi, Bluetooth, mobile data, airplane mode, battery saver,
Do Not Disturb, location, auto-rotate, NFC, brightness. The phone runs them through Jarvis' shell helper
(native action settings.set -> tap/TapServer.java SET, a fixed list of commands)."""
import re
from .engine import skill, device_kind
from .skills import CLIENT

LAPTOP_OK = {"wifi", "bluetooth", "airplane", "batterysaver", "autobrightness", "brightness"}


def _kind(text):
    """The device named in the sentence ("on my laptop"), else the device he's talking on if it can, else the phone."""
    k = device_kind(text)
    if k:
        return k
    return None if "settings.set" in (CLIENT.get().get("caps") or []) else "phone"


def _here():
    return (CLIENT.get() or {}).get("kind")

NAMES = [
    (r"wi-?fi|wireless|internet", "wifi", "Wi-Fi"),
    (r"bluetooth|blue tooth", "bluetooth", "Bluetooth"),
    (r"mobile data|cellular data|data", "data", "mobile data"),
    (r"airplane mode|aeroplane mode|flight mode|airplane|flight", "airplane", "airplane mode"),
    (r"battery saver|power saving|power saver|battery saving|low power mode", "batterysaver", "battery saver"),
    (r"do not disturb|don't disturb|dnd|silent mode|focus mode", "dnd", "Do Not Disturb"),
    (r"location|gps", "location", "location"),
    (r"auto ?rotate|auto ?rotation|rotation|screen rotation", "rotation", "auto-rotate"),
    (r"nfc", "nfc", "NFC"),
    (r"auto ?brightness|adaptive brightness", "autobrightness", "adaptive brightness"),
]
WHAT = "|".join(n[0] for n in NAMES)
ON = r"turn on|switch on|enable|activate|start|put on"
OFF = r"turn off|switch off|disable|deactivate|stop|kill"


def _which(word):
    for rx, key, label in NAMES:
        if re.fullmatch(rx, word.strip()):
            return key, label
    return None, None


def _do(key, label, on, text=""):
    kind = _kind(text)
    dev = kind or _here() or "phone"
    if dev == "laptop" and key not in LAPTOP_OK:
        return dict(say=f"I can't change {label} on the laptop, sir. Only on your phone.")
    say = f"{label[0].upper() + label[1:]} {'on' if on else 'off'}" + (f" on your {dev}" if kind else "") + ", sir."
    if key == "wifi" and not on and dev == "phone":
        say = "Wi-Fi off, sir. I'll stay connected over mobile data."
    return dict(say=say, native=dict(action="settings.set", args=dict(name=key, value="on" if on else "off"), kind=kind))


@skill("phone_setting",
       [rf"^(?:please )?(?P<op>{ON}|{OFF})\s+(?:the |my )?(?P<what>{WHAT})(?:\s+on (?:my |the )?(?:phone|laptop|computer|pc))?$",
        rf"^(?:please )?(?:turn |switch |put )?(?:the |my )?(?P<what>{WHAT})\s+(?P<op>on|off)(?:\s+on (?:my |the )?(?:phone|laptop|computer|pc))?$"],
       ["turn off wifi", "turn on bluetooth", "enable battery saver", "do not disturb on"],
       help="Phone settings: “turn off Wi-Fi”, “battery saver on”, “brightness 40 percent”", group="Phone & devices", priority=3)
def phone_setting(s, text):
    key, label = _which(s["what"])
    if not key:
        return dict(say="", miss=True)
    on = bool(re.fullmatch(rf"on|{ON}", s["op"]))
    return _do(key, label, on, text)


@skill("brightness",
       [r"\b(?:set |change |put )?(?:the |my )?(?:screen )?brightness (?:to |at )?(?P<n>\d{1,3})\s*(?:%|percent)?",
        r"\b(?P<word>max(?:imum)?|full|min(?:imum)?|lowest|half)\s+(?:screen )?brightness\b",
        r"\b(?:screen )?brightness\s+(?P<dir>up|down|higher|lower)\b|\b(?P<dir2>brighter|dimmer|dim) (?:the )?screen\b|\bmake (?:the )?screen (?P<dir3>brighter|dimmer)\b"],
       ["brightness 50 percent", "dim the screen", "maximum brightness"], help="“brightness 40 percent”, “dim the screen”",
       group="Phone & devices", priority=3)
def brightness(s, text):
    if s.get("n"):
        n = max(1, min(100, int(s["n"])))
    elif s.get("word"):
        n = {"max": 100, "maximum": 100, "full": 100, "min": 5, "minimum": 5, "lowest": 5, "half": 50}[s["word"]]
    else:
        d = s.get("dir") or s.get("dir2") or s.get("dir3") or ""
        n = 80 if d in ("up", "higher", "brighter") else 25
    kind = _kind(text)
    return dict(say=f"Brightness {n} percent" + (f" on your {kind}" if kind else "") + ", sir.",
                native=dict(action="settings.set", args=dict(name="brightness", value=str(n)), kind=kind))
