# Jarvis native apps: contract

Every app (Android, Windows, the Jarvis tab in DevCon on iPad) shows the same web client,
https://jarvis.example.invalid, in a web view, and adds a **native bridge**. The page works without the bridge,
in a plain browser; with the bridge it gets better speech and device powers. The brain runs on the server and never
touches devices directly. It asks the page, or an app's background link, to run **actions**.

## 1. Page ⇄ app bridge

The page calls the app with one JSON message:

```
{ "id": "<random>", "action": "<name>", "args": { ... } }
```

How each platform delivers it:

| Platform | Page → app | App → page |
|---|---|---|
| Android | `window.JarvisNative.post(jsonString)` (`addJavascriptInterface`) | `webView.evaluateJavascript("window.jarvisNative(<json>)")` |
| iPad (DevCon tab) | `window.webkit.messageHandlers.jarvis.postMessage(obj)` | `evaluateJavaScript("window.jarvisNative(<json>)")` |
| Windows (WebView2) | `window.chrome.webview.postMessage(obj)` | `CoreWebView2.ExecuteScriptAsync("window.jarvisNative(<json>)")` |

The app answers every request with `{ "id": "<same id>", "ok": true, "data": ... }`, or `{ "id", "ok": false, "error": "text" }`.
It sends events with no id, such as `{ "event": "speech", ... }`, through the same `window.jarvisNative(...)` call.

The app's user agent must contain `JarvisApp/<platform>/<version>`, for example `JarvisApp/android/1.0.0`.

### Actions every app must support

| action | args | data |
|---|---|---|
| `info` | – | `{ platform: "android"/"ios"/"windows", device: "phone"/"ipad"/"laptop", name, version, caps: [action names supported] }` |
| `listen.start` | `{ lang: "en-IN", continuous: bool }` | `null`. Then sends events (below) |
| `listen.stop` | – | `null` |

Speech events the app sends:
- `{event:"speech", text, final:false}` while you speak.
- `{event:"speech", text, final:true}` per finished phrase.
- `{event:"speech_end"}` when recognition stops. In `continuous` mode the app restarts the recognizer itself until `listen.stop`.
- `{event:"speech_error", error}` when something goes wrong.

Use the best on-device engine:
- Android: `SpeechRecognizer.createOnDeviceSpeechRecognizer` (API 31+) when available, else `SpeechRecognizer` with `EXTRA_PREFER_OFFLINE`.
- iPad: `SFSpeechRecognizer` with `requiresOnDeviceRecognition` when `supportsOnDeviceRecognition`.
- Windows: `Windows.Media.SpeechRecognition` dictation.

Mute the recognizer, or ignore what it hears, while the page plays Jarvis' voice. The page sends `listen.stop` before it speaks, so honour that.

Wake word: an app that can listen in the background sends `{event:"wake"}` when it hears "Jarvis" and brings its window or activity to the front. These are:
- Windows: always, through an offline `SpeechRecognitionListConstraint` (["jarvis", "hey jarvis", "ok jarvis"]).
- Android: only while the optional "Hey Jarvis" foreground service is on.

The page then starts listening for the command.

### Device actions (each app lists what it supports in `caps`)

| action | args | data | Android | iPad | Windows |
|---|---|---|---|---|---|
| `timer.set` | `{seconds, label}` | `null` | Clock app `AlarmClock.ACTION_SET_TIMER` with `EXTRA_SKIP_UI` | local notification at the end | toast + sound at the end |
| `alarm.set` | `{hour, minute, label, days?: [1-7], 1 = Sunday}` | `null` | `AlarmClock.ACTION_SET_ALARM`, `EXTRA_SKIP_UI` | local notification (repeating if days) | toast at that time (app must be running) |
| `calendar.list` | `{from: ISO, to: ISO}` | `[{title, start, end, allDay, location, calendar}]` | `CalendarContract` (READ_CALENDAR) | EventKit | – (later: Outlook) |
| `calendar.add` | `{title, start, end, location?}` | `{id}` | `CalendarContract` insert (WRITE_CALENDAR), default calendar | EventKit | – |
| `reminders.add` | `{title, due?: ISO}` | `{id}` | – | EventKit reminders | – |
| `reminders.list` | `{}` | `[{title, due, done}]` | – | EventKit | – |
| `contacts.find` | `{name}` | `[{name, phones: []}]` | ContactsContract (READ_CONTACTS) | – | – |
| `call` | `{number}` | `null` | `ACTION_CALL` (CALL_PHONE), else `ACTION_DIAL` | – | – |
| `sms.send` | `{number, text}` | `null` | `SmsManager` (SEND_SMS) | – | – |
| `app.open` | `{name}` | `{opened: "<label>"}` | best fuzzy match of launcher apps | – (iOS can't) | Start-menu shortcuts and `shell:AppsFolder` |
| `url.open` | `{url}` | `null` | intent VIEW | `UIApplication.open` | default browser |
| `volume.set` | `{level: 0-100}` | `null` | `AudioManager` STREAM_MUSIC | – | Core Audio endpoint volume |
| `volume.change` | `{delta: -100..100}` | `{level}` | ✓ | – | ✓ |
| `media` | `{key: "play"/"pause"/"next"/"prev"}` | `null` | `AudioManager.dispatchMediaKeyEvent` | – | `keybd_event` media keys |
| `battery` | – | `{level, charging}` | ✓ | `UIDevice` | `SystemInformation.PowerStatus` |
| `flashlight` | `{on}` | `null` | `CameraManager.setTorchMode` | – | – |
| `lock` | – | `null` | – | – | `LockWorkStation` |
| `music.play` | `{songs: [{id,title,artist,albumId,duration}], i: 0}` | `null` | open the Encore app (`org.selfhosted.encore`) with intent extra `jarvis_play` = JSON; Encore plays natively | – | the page plays it |
| `notify` | `{title, body, url?}` (url: tap opens it) | `null` | notification | local notification | toast |

Ask for runtime permissions only when an action first needs them. If one is refused, answer `ok:false` with error `"permission"`.

## 2. Background link (apps that can stay connected)

So that "set an alarm on my phone" works when you're talking to the laptop, every app that can run in the background keeps one
Server-Sent Events link to the brain. That means the Android foreground service (on by default; it uses about 0 % CPU while idle) and the Windows tray app.

```
GET  https://jarvis.example.invalid/api/device/events?id=<stable device id>&kind=phone|ipad|laptop&name=<name>&caps=<comma list>
     (cookie jarvis_session from the web view's login; reconnect after 3 s on drop; the server sends ": ping" every 20 s)
  event: action   data: {"rid": "...", "action": "...", "args": {...}}
POST https://jarvis.example.invalid/api/device/result   {"rid": "...", "ok": true, "data": ...}
```

The app runs the action exactly as if the page had asked, then posts the result. Android reads the cookie from
`CookieManager`, Windows from the WebView2 cookie manager. Use the same stable device id the page reports, and the page reports it in its client context.

## 3. Builds and releases

See the [setup guide](../README.md) for native build instructions.
