package org.selfhosted.jarvis

import android.annotation.SuppressLint
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.PixelFormat
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioPlaybackConfiguration
import android.media.MediaRecorder
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.provider.Settings
import android.speech.RecognitionListener
import android.speech.RecognizerIntent
import android.speech.SpeechRecognizer
import android.text.TextUtils
import android.util.Log
import android.util.TypedValue
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import android.widget.LinearLayout
import android.widget.TextView
import com.google.mlkit.common.model.DownloadConditions
import com.google.mlkit.nl.translate.TranslateLanguage
import com.google.mlkit.nl.translate.Translation
import com.google.mlkit.nl.translate.Translator
import com.google.mlkit.nl.translate.TranslatorOptions
import org.json.JSONArray
import org.json.JSONObject
import java.io.InputStream
import java.io.OutputStream
import kotlin.concurrent.thread

/**
 * Live call + meeting translation, all on the phone.
 * Meetings (Teams, Zoom, Meet, WhatsApp / other VoIP apps, meetings in a mobile browser): AudioManager mode
 * IN_COMMUNICATION or a USAGE_VOICE_COMMUNICATION player -> "Translate this meeting?" -> the helper's VOIP capture
 * (the app's far-side sound, the owner still hears it) -> same recogniser / translation / captions / suggested replies.
 * Live call translation, all on the phone:
 *   call starts (AudioManager mode IN_CALL) -> Jarvis' own shell helper (ShellHelper / tap.TapServer) records
 *   VOICE_DOWNLINK = only the other person -> 16 kHz PCM -> Android SpeechRecognizer fed from that audio
 *   (EXTRA_AUDIO_SOURCE, offline German) -> ML Kit offline translation -> floating caption card.
 * Nothing is recorded to storage and no audio leaves the phone.
 */
object CallTranslate {
    private const val TAG = "JarvisCall"
    private val main = Handler(Looper.getMainLooper())
    private lateinit var app: Context

    private val logs = ArrayDeque<String>()
    fun log(s: String) {
        Log.i(TAG, s)
        val t = java.text.SimpleDateFormat("HH:mm:ss", java.util.Locale.US).format(java.util.Date())
        synchronized(logs) { logs.addLast("$t $s"); while (logs.size > 80) logs.removeFirst() }
    }

    // ---------------- settings ----------------
    private fun sp() = app.getSharedPreferences("calltr", 0)
    fun enabled() = sp().getBoolean("on", true)
    /** Only German, English and Hindi (owner 2026-11-21, same as the Windows app); "auto" = any of the three. */
    private fun clampFrom(v: String?): String = when {
        v == null -> "de-DE"
        v == "auto" -> "auto"
        v.startsWith("en") -> "en-IN"
        v.startsWith("hi") -> "hi-IN"
        else -> "de-DE"
    }
    private fun fromPref() = clampFrom(sp().getString("from", "de-DE"))
    private fun isAuto() = fromPref() == "auto"
    @Volatile private var autoLang = "de-DE"      // auto: the language heard last
    private fun from() = fromPref().let { if (it == "auto") autoLang else it }
    private fun to() = (sp().getString("to", "en") ?: "en").substring(0, 2).let { if (it == "de" || it == "hi") it else "en" }
    /** Meetings too (Teams, Zoom, Meet, WhatsApp calls, browser meetings). */
    private fun meetOn() = sp().getBoolean("meet", true)
    /** Capture for meetings: auto (render; loop only if render cannot start) | render | loop | mic */
    private fun voipMode() = sp().getString("voip", "auto") ?: "auto"
    /** auto | ondevice | default | a RecognitionService component "pkg/cls" */
    private fun engine() = sp().getString("engine", "auto") ?: "auto"
    private fun source() = sp().getInt("source", MediaRecorder.AudioSource.VOICE_DOWNLINK)

    private var inited = false
    fun init(ctx: Context) {
        if (inited) return
        inited = true
        app = ctx.applicationContext
        ShellHelper.init(app)
        MeetPanel.init(app)
        MeetPanel.onPause = { p ->
            sugPaused = p; log("suggestions ${if (p) "paused" else "resumed"}")
            if (p) { main.removeCallbacks(sugRun); ++sugSeq } else suggestSoon()
        }
        try {
            val am = app.getSystemService(AudioManager::class.java)
            am.addOnModeChangedListener(app.mainExecutor) { onMode(it) }
            am.registerAudioPlaybackCallback(object : AudioManager.AudioPlaybackCallback() {
                override fun onPlaybackConfigChanged(configs: MutableList<AudioPlaybackConfiguration>) { players(configs) }
            }, main)
            players(am.activePlaybackConfigurations)
            onMode(am.mode)
        } catch (e: Throwable) { log("mode listener: $e") }
        if (enabled()) {
            prepareTranslator()
            if (ShellHelper.paired()) ShellHelper.ensure("start") { ok, _ -> helperUp = ok }   // after a restart
        }
    }

    /** Network changed (Wi-Fi joined): if the helper isn't running yet (e.g. phone restarted away from Wi-Fi), start it. */
    fun networkChanged() {
        if (inited && enabled() && ShellHelper.paired()) main.postDelayed({ ShellHelper.ensure("network") { ok, _ -> helperUp = ok } }, 5000)
    }

    /** ask (default): "Translate this call?" card when a call starts | auto: start at once | off */
    private fun askMode() = sp().getString("mode", "ask") ?: "ask"
    private var inCall = false

    private fun onMode(mode: Int) {
        log("audio mode $mode")
        val c = mode == AudioManager.MODE_IN_COMMUNICATION
        if (c != comm) { comm = c; commChanged() }
        if (mode == AudioManager.MODE_IN_CALL) {
            if (inCall) return
            inCall = true
            if (kind == "meeting") { if (wantRun) stop("phone call"); dismissAsk() }
            if (!enabled()) return
            when (askMode()) { "auto" -> { kind = "call"; start("call") }; "ask" -> ask() }
        } else if (mode == AudioManager.MODE_NORMAL && inCall) {
            inCall = false
            dismissAsk()
            if (wantRun && kind == "call") stop("call ended")
        }
    }

    // ---------------- meetings: Teams, Zoom, Meet, WhatsApp / VoIP, browser meetings ----------------
    private const val GRACE = 20_000L          // a meeting only ends after 20 s without its sound (Windows: early ends)
    @Volatile private var comm = false         // AudioManager MODE_IN_COMMUNICATION
    @Volatile private var vcPlaying = false    // a USAGE_VOICE_COMMUNICATION player exists (from the playback callback)
    @Volatile private var vcHelper: Boolean? = null   // same, but from the helper (real uids, started players only, without its own replay)
    private var meeting = false                // a meeting is going on (after the 3 s check)
    private var meetApp = ""; private var meetPkg = ""; private var meetTitle = ""
    private var meetDismissed = false          // ✕ / "No" for this meeting: don't ask again until it ends
    private var simUntil = 0L
    private val meetCheck = Runnable { checkMeeting() }
    private val meetEnd = Runnable { meetingEnded() }

    private fun players(l: List<AudioPlaybackConfiguration>) {
        val v = l.any { it.audioAttributes.usage == AudioAttributes.USAGE_VOICE_COMMUNICATION }
        if (v != vcPlaying) { vcPlaying = v; log("voice playback ${if (v) "on" else "off"}"); commChanged() }
    }

    /** While a meeting runs and the helper is up, ask it every 4 s who really plays (state started, not its own replay). */
    private val poll = object : Runnable {
        override fun run() {
            if (!meeting) { vcHelper = null; return }
            if (helperUp) thread(name = "meet-who", isDaemon = true) {
                val r = try { ShellHelper.json("WHO", 3000) } catch (_: Exception) { null }
                val v = r?.optJSONArray("players")?.let { a -> (0 until a.length()).map { a.getJSONObject(it) }.any {
                    it.optInt("usage") == AudioAttributes.USAGE_VOICE_COMMUNICATION && it.optInt("uid") != 2000 && it.optInt("state", 2) == 2 } }
                main.post { if (meeting && v != vcHelper) { vcHelper = v; commChanged() } }
            }
            main.postDelayed(this, 4000)
        }
    }

    private fun meetActive() = !inCall && (comm || (vcHelper ?: vcPlaying))

    private fun commChanged() {
        if (meetActive()) {
            main.removeCallbacks(meetEnd)
            if (!meeting) { main.removeCallbacks(meetCheck); main.postDelayed(meetCheck, 3000) }
        } else {
            main.removeCallbacks(meetCheck)
            if (meeting) { main.removeCallbacks(meetEnd); main.postDelayed(meetEnd, GRACE) }
        }
    }

    private fun checkMeeting() {
        if (meeting || !meetActive()) return
        meeting = true; meetDismissed = false
        main.removeCallbacks(poll); main.postDelayed(poll, 4000)
        log("meeting audio (mode ${if (comm) "communication" else "normal"}, voice player $vcPlaying)")
        if (!enabled() || !meetOn() || askMode() == "off") return
        whoPlays { pkg, title ->
            if (!meeting || wantRun) return@whoPlays
            if (pkg == app.packageName && System.currentTimeMillis() > simUntil) { log("meeting audio is Jarvis itself: ignored"); return@whoPlays }
            meetPkg = pkg; meetTitle = title
            meetApp = if (System.currentTimeMillis() < simUntil) "Test meeting" else appName(pkg)
            log("meeting: $meetApp ($pkg)")
            when (askMode()) { "auto" -> startMeeting("meeting"); "ask" -> askMeeting() }
        }
    }

    private fun meetingEnded() {
        if (!meeting || meetActive()) return
        meeting = false; vcHelper = null
        main.removeCallbacks(poll)
        log("meeting ended (no meeting sound for ${GRACE / 1000} s)")
        if (kind == "meeting") { dismissAsk(); if (wantRun) stop("meeting ended") }
    }

    /** Which app makes the meeting sound: the helper sees real uids; else the app in front (accessibility). cb on main. */
    private fun whoPlays(cb: (String, String) -> Unit) {
        thread(name = "meet-id", isDaemon = true) {
            var pkg = ""
            if (helperUp) try {
                val r = ShellHelper.json("WHO", 3000)
                fun first(arr: org.json.JSONArray?, ok: (org.json.JSONObject) -> Boolean): String {
                    if (arr == null) return ""
                    for (i in 0 until arr.length()) {
                        val o = arr.getJSONObject(i)
                        if (!ok(o)) continue
                        val ps = o.optJSONArray("pkgs") ?: continue
                        for (k in 0 until ps.length()) { val x = ps.getString(k); if (x != "com.android.shell") return x }
                    }
                    return ""
                }
                // system uids (1000 = keychain, settings... shared uid) keep idle voice players around: skip them.
                // Best: an app playing voice right now (state 2 = started); then the app recording voice (the meeting's mic);
                // then any app with a voice player.
                fun appUid(o: org.json.JSONObject) = o.optInt("uid") >= 10000 && o.optInt("uid") != android.os.Process.myUid()
                val players = r.optJSONArray("players")
                pkg = first(players) { it.optInt("usage") == AudioAttributes.USAGE_VOICE_COMMUNICATION && appUid(it) && it.optInt("state") == 2 }
                    .ifEmpty { first(r.optJSONArray("recorders")) { it.optInt("source") == MediaRecorder.AudioSource.VOICE_COMMUNICATION && appUid(it) } }
                    .ifEmpty { first(players) { it.optInt("usage") == AudioAttributes.USAGE_VOICE_COMMUNICATION && appUid(it) } }
            } catch (e: Exception) { log("who: ${e.javaClass.simpleName}") }
            var title = ""
            try {
                ScreenReader.context()?.let { c ->
                    if (pkg.isEmpty()) pkg = c.optString("app")
                    if (c.optString("app") == pkg) title = listOf(c.optString("title"), c.optString("url")).filter { it.isNotBlank() }.joinToString(" · ").take(160)
                }
            } catch (_: Exception) {}
            main.post { cb(pkg, title) }
        }
    }

    private val NAMES = mapOf(
        "com.microsoft.teams" to "Teams", "com.microsoft.skydrive" to "Teams", "us.zoom.videomeetings" to "Zoom",
        "com.google.android.apps.meetings" to "Google Meet", "com.google.android.gm" to "Google Meet (Gmail)", "com.google.android.apps.tachyon" to "Google Meet",
        "com.whatsapp" to "WhatsApp", "com.whatsapp.w4b" to "WhatsApp Business", "org.telegram.messenger" to "Telegram",
        "com.skype.raider" to "Skype", "com.discord" to "Discord", "com.facebook.orca" to "Messenger", "com.Slack" to "Slack",
        "com.cisco.webex.meetings" to "Webex", "com.android.chrome" to "Chrome", "com.sec.android.app.sbrowser" to "Samsung Internet",
        "org.mozilla.firefox" to "Firefox", "com.microsoft.emmx" to "Edge", "com.brave.browser" to "Brave", "com.opera.browser" to "Opera",
        "com.google.android.tts" to "Test meeting")

    private fun appName(pkg: String): String = NAMES[pkg] ?: try {
        app.packageManager.getApplicationLabel(app.packageManager.getApplicationInfo(pkg, 0)).toString()
    } catch (_: Exception) { if (pkg.isEmpty()) "this meeting" else pkg.substringAfterLast('.') }

    private fun askMeeting() {
        if (askOpen || wantRun || meetDismissed) return
        askOpen = Bubble.ask(app, "Translate this meeting?", "$meetApp · ${langLine()}, shown next to me",
            onYes = { askOpen = false; main.removeCallbacks(askTimeout); startMeeting("meeting") },
            onNo = { askOpen = false; meetDismissed = true; main.removeCallbacks(askTimeout) })
        if (askOpen) { main.postDelayed(askTimeout, 45_000); log("asked: translate this meeting? ($meetApp)") } else log("ask: can't draw")
    }

    private fun langLine(): String {
        val src = if (isAuto()) "German / English / Hindi" else java.util.Locale.forLanguageTag(from()).getDisplayLanguage(java.util.Locale.ENGLISH)
        return "$src → " + java.util.Locale.forLanguageTag(to()).getDisplayLanguage(java.util.Locale.ENGLISH)
    }

    fun startMeeting(why: String, name: String? = null) = main.post {
        if (wantRun) return@post
        if (name != null) { meetApp = name; meetPkg = "" }
        if (meetApp.isEmpty()) meetApp = "this meeting"
        kind = "meeting"
        start(why)
    }

    /**
     * Test far end (no real meeting needed): MODE_IN_COMMUNICATION + speech played with USAGE_VOICE_COMMUNICATION
     * (the TTS engine's player, like a VoIP app's), repeated for `seconds`, then the mode goes back to normal.
     */
    private var simTts: android.speech.tts.TextToSpeech? = null
    fun simulate(text: String, lang: String, seconds: Int) = main.post {
        simTts?.shutdown()
        val am = app.getSystemService(AudioManager::class.java)
        simUntil = System.currentTimeMillis() + seconds * 1000L + 5000
        var tts: android.speech.tts.TextToSpeech? = null
        tts = android.speech.tts.TextToSpeech(app) { st ->
            val t = tts ?: return@TextToSpeech
            if (st != android.speech.tts.TextToSpeech.SUCCESS) { log("sim: tts init $st"); return@TextToSpeech }
            t.setLanguage(java.util.Locale.forLanguageTag(lang))
            t.setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_VOICE_COMMUNICATION).setContentType(AudioAttributes.CONTENT_TYPE_SPEECH).build())
            try { am.mode = AudioManager.MODE_IN_COMMUNICATION } catch (e: Exception) { log("sim: mode $e") }
            log("sim: far end speaks for $seconds s")
            val end = System.currentTimeMillis() + seconds * 1000L
            t.setOnUtteranceProgressListener(object : android.speech.tts.UtteranceProgressListener() {
                override fun onStart(id: String?) {}
                override fun onError(id: String?) { log("sim: tts error") }
                override fun onDone(id: String?) {
                    main.post {
                        if (simTts !== t) return@post
                        if (System.currentTimeMillis() < end) {
                            if (id == "say") t.playSilentUtterance(1800, android.speech.tts.TextToSpeech.QUEUE_ADD, "gap")
                            else t.speak(text, android.speech.tts.TextToSpeech.QUEUE_ADD, null, "say")
                        } else {
                            log("sim: far end done"); try { am.mode = AudioManager.MODE_NORMAL } catch (_: Exception) {}
                            t.shutdown(); simTts = null
                        }
                    }
                }
            })
            t.speak(text, android.speech.tts.TextToSpeech.QUEUE_FLUSH, null, "say")
        }
        simTts = tts
    }

    fun simulateStop() = main.post {
        simTts?.let { it.stop(); it.shutdown() }; simTts = null
        try { app.getSystemService(AudioManager::class.java).mode = AudioManager.MODE_NORMAL } catch (_: Exception) {}
    }

    // ---------------- "Translate this call?" ----------------
    private val askTimeout = Runnable { dismissAsk() }

    private var askOpen = false
    private fun ask() {
        if (askOpen || wantRun) return
        val src = java.util.Locale.forLanguageTag(from()).getDisplayLanguage(java.util.Locale.ENGLISH)
        val dst = java.util.Locale.forLanguageTag(to()).getDisplayLanguage(java.util.Locale.ENGLISH)
        askOpen = Bubble.ask(app, "Translate this call?", "$src → $dst, shown next to me",
            onYes = { askOpen = false; main.removeCallbacks(askTimeout); kind = "call"; start("call") },
            onNo = { askOpen = false; main.removeCallbacks(askTimeout) })
        if (askOpen) { main.postDelayed(askTimeout, 45_000); log("asked: translate this call?") } else log("ask: can't draw")
    }

    private fun dismissAsk() {
        main.removeCallbacks(askTimeout)
        if (askOpen) { askOpen = false; Bubble.askDone() }
    }

    // ---------------- shell helper (built in, replaces Shizuku) ----------------
    fun helperState(): String = when {
        !ShellHelper.paired() -> "not set up"
        else -> if (helperUp) "running" else "stopped"
    }
    @Volatile private var helperUp = false

    private var asked = false
    /** When the Jarvis app is opened: start the helper (or show the one-time setup notification). */
    fun askOnce() {
        if (asked || !enabled()) return
        asked = true
        ShellHelper.ensure("app opened") { ok, _ -> helperUp = ok }
    }

    /** Settings "Connect": not paired yet -> open Developer options + pairing notification; else (re)start the helper. */
    fun setup(): String {
        if (!ShellHelper.paired()) { ShellHelper.notifySetup(); ShellHelper.openDebugSettings(); return "not set up" }
        ShellHelper.ensure("setup") { ok, msg -> helperUp = ok; log("setup: " + if (ok) "running" else msg) }
        return helperState()
    }

    private fun connectHelper() {
        ShellHelper.ensure("call") { ok, msg ->
            helperUp = ok
            main.post {
                if (!wantRun) return@post
                if (ok) startCapture()
                else if (kind == "meeting" && voipMode() == "mic") startCapture()
                else status(when (msg) {
                    "setup" -> "One-time setup needed: see the Jarvis notification"
                    "no wifi" -> "Connect to Wi-Fi once after a restart to start call translate"
                    "debugging off" -> "Turn on Wireless debugging once"
                    "starting" -> "Starting…"
                    else -> "Couldn't start ($msg)"
                })
            }
        }
    }

    // ---------------- run / stop ----------------
    @Volatile private var wantRun = false
    private var reason = ""
    @Volatile private var input: InputStream? = null
    @Volatile private var bytesIn = 0L
    @Volatile private var level = 0
    private var peak = 0

    /** "call" or "meeting": what is being translated (set before start). */
    @Volatile private var kind = "call"
    private var capMethod = ""
    @Volatile private var forceLoop = false

    /** why = "call" / "meeting" (automatic) or "manual" (test from the page / remote). */
    fun start(why: String) = main.post {
        if (wantRun) return@post
        if (why == "manual") kind = "call"
        wantRun = true; reason = why; bytesIn = 0; lines.clear(); history.clear(); live = ""; liveDe = ""; engIdx = 0; failures = 0
        capMethod = ""; forceLoop = false; sugPaused = false; switchOk = true; autoLang = autoLang.ifEmpty { "de-DE" }
        log("start ($why)")
        if (!Settings.canDrawOverlays(app)) log("no overlay permission")
        show(); status("Connecting…")
        MeetPanel.begin(if (kind == "meeting") meetApp.ifEmpty { "Meeting" } else "Phone call", suggestOn())
        prepareTranslator()
        if (LinkService.instance?.micOn != true) try {
            app.startActivity(Intent(app, MicActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION))
        } catch (e: Exception) { log("mic activity: $e") }
        connectHelper()
    }

    fun stop(why: String) = main.post {
        if (!wantRun) return@post
        wantRun = false
        log("stop ($why)")
        if (kind == "meeting" && why == "closed") meetDismissed = true
        MeetPanel.end()
        stopSession()
        try { input?.close() } catch (_: Exception) {}
        input = null
        main.postDelayed({ if (!wantRun) hide() }, if (why == "closed") 0L else 1500L)
    }

    private fun startCapture() {
        if (!wantRun || input != null) return
        thread(name = "call-tap", isDaemon = true) {
            val ins = if (kind == "meeting") meetingAudio() ?: return@thread else try { ShellHelper.tap(source()) } catch (e: Exception) {
                log("tap: $e"); helperUp = false; status("Couldn't start the call audio"); return@thread
            }
            main.post {
                if (!wantRun) { try { ins.close() } catch (_: Exception) {}; return@post }
                input = ins
                status(if (capMethod == "mic") "Listening through the microphone (put the meeting on speaker)…" else "Listening…")
                val startBytes = bytesIn
                main.postDelayed({ if (wantRun && input === ins && bytesIn == startBytes) status(if (kind == "meeting") "No meeting audio arriving" else "No call audio arriving") }, 6000)
                thread(name = "call-pump", isDaemon = true) { pump(ins) }
                startSession()
            }
        }
    }

    /**
     * Meeting sound through the helper: VOIP (the app's own far-side sound; the owner keeps hearing it), else the
     * microphone (speaker sound; also hears the owner). Runs on a worker thread; null = failed (status shown).
     */
    private fun meetingAudio(): InputStream? {
        val m = if (forceLoop && voipMode() == "auto") "loop" else voipMode()
        if (m != "mic" && helperUp) {
            try {
                val (sock, method) = ShellHelper.voip(m)
                capMethod = method
                log("meeting audio: $method")
                return sock.getInputStream()
            } catch (e: Exception) { log("voip: ${e.message}") }
        }
        return try {
            capMethod = "mic"
            log("meeting audio: microphone")
            ShellHelper.tap(MediaRecorder.AudioSource.VOICE_RECOGNITION)
        } catch (e: Exception) {
            log("mic tap: $e"); helperUp = false; status("Couldn't get the meeting audio (helper not running)"); null
        }
    }

    /** Moves call audio to the recogniser's pipe; keeps ~1 s so nothing is lost while a new session starts. */
    private val backlog = ArrayDeque<ByteArray>()
    private fun pump(ins: InputStream) {
        val buf = ByteArray(640)
        var got = 0L; var anySound = false
        try {
            while (wantRun) {
                var n = 0
                while (n < buf.size) { val r = ins.read(buf, n, buf.size - n); if (r < 0) throw java.io.EOFException(); n += r }
                bytesIn += n
                var sum = 0L
                for (i in 0 until n step 2) { val v = (buf[i].toInt() and 0xff) or (buf[i + 1].toInt() shl 8); sum += v.toLong() * v }
                level = Math.sqrt(sum.toDouble() / (n / 2)).toInt()
                got += n; if (sum > 0) anySound = true
                // render copy gives exact digital silence when the app forbids capture: 15 s of zeros while the
                // meeting app really plays -> switch to loop (rerouted + played back by the helper)
                // (No automatic switch to "loop" on silence any more: a meeting is often silent for a while after
                // joining, and on the owner's Samsung the loop route gave loud noise instead of speech for Meet.
                // render works there; loop is only used when render can't be set up at all.)
                peak = maxOf(peak, level)
                if (bytesIn % 64000L < 640) { log("call audio ${bytesIn / 32000} s, loudest $peak"); peak = 0 }
                val s = sink
                if (s == null) synchronized(backlog) { backlog.addLast(buf.copyOf()); while (backlog.size > 50) backlog.removeFirst() }
                else try { s.write(buf) } catch (e: Exception) { if (sink === s) sink = null }
            }
        } catch (e: Exception) {
            log("call audio ended: ${e.javaClass.simpleName}")
            try { ins.close() } catch (_: Exception) {}
            if (wantRun) main.postDelayed({ if (wantRun && input === ins) { input = null; connectHelper() } }, 1500)
        }
    }

    // ---------------- speech recognition from the call audio ----------------
    private var rec: SpeechRecognizer? = null
    @Volatile private var sink: OutputStream? = null
    private var readEnd: ParcelFileDescriptor? = null
    private var sessionAt = 0L
    private var failures = 0
    var engineUsed = ""

    private const val GOOGLE_SPEECH = "com.google.android.tts/com.google.android.apps.speech.tts.googletts.service.GoogleTTSRecognitionService"
    private var engIdx = 0

    /** Engines to try, best first. "Speech Services by Google" holds the offline language packs you download in its settings. */
    private fun candidates(): List<String> {
        val e = engine()
        if (e != "auto") return listOf(e)
        val out = ArrayList<String>()
        if (installed(GOOGLE_SPEECH)) out.add(GOOGLE_SPEECH)
        try { if (SpeechRecognizer.isOnDeviceRecognitionAvailable(app)) out.add("ondevice") } catch (_: Exception) {}
        out.add("default")
        return out
    }

    private fun installed(comp: String): Boolean = try {
        val cn = ComponentName.unflattenFromString(comp)!!
        app.packageManager.queryIntentServices(Intent("android.speech.RecognitionService").setPackage(cn.packageName), 0).any { it.serviceInfo.name == cn.className }
    } catch (_: Exception) { false }

    private fun makeRecognizer(): SpeechRecognizer {
        val list = candidates()
        val e = list[engIdx.coerceIn(0, list.size - 1)]
        engineUsed = e
        return when {
            e.contains('/') -> SpeechRecognizer.createSpeechRecognizer(app, ComponentName.unflattenFromString(e))
            e == "ondevice" -> SpeechRecognizer.createOnDeviceSpeechRecognizer(app)
            else -> SpeechRecognizer.createSpeechRecognizer(app)
        }
    }

    /** This engine can't do the language (or keeps failing at once): use the next one. */
    private fun nextEngine(why: String) {
        val n = candidates().size
        if (engIdx < n - 1) { engIdx++; failures = 0; log("switching engine ($why) -> ${candidates()[engIdx]}") }
    }

    private fun startSession() {
        if (!wantRun || input == null) return
        stopSession()
        val r = try { makeRecognizer() } catch (e: Exception) { log("recogniser: $e"); status("No speech recogniser"); return }
        rec = r
        val (read, write) = ParcelFileDescriptor.createPipe()
        readEnd = read
        val out = ParcelFileDescriptor.AutoCloseOutputStream(write)
        synchronized(backlog) { try { backlog.forEach { out.write(it) } } catch (_: Exception) {}; backlog.clear() }
        sink = out
        r.setRecognitionListener(listener(r))
        val i = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH).apply {
            putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            putExtra(RecognizerIntent.EXTRA_LANGUAGE, from())
            putExtra(RecognizerIntent.EXTRA_PARTIAL_RESULTS, true)
            putExtra(RecognizerIntent.EXTRA_PREFER_OFFLINE, true)
            putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE, read)
            putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE_CHANNEL_COUNT, 1)
            putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE_ENCODING, AudioFormat.ENCODING_PCM_16BIT)
            putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE_SAMPLING_RATE, 16000)
            putExtra(RecognizerIntent.EXTRA_SEGMENTED_SESSION, RecognizerIntent.EXTRA_AUDIO_SOURCE)
            putExtra(RecognizerIntent.EXTRA_CALLING_PACKAGE, app.packageName)
            if (isAuto() && switchOk && android.os.Build.VERSION.SDK_INT >= 34) {
                // "Any": German / English / Hindi only (the owner's three offline packs)
                val three = ArrayList(listOf(from(), "de-DE", "en-IN", "hi-IN").distinct())
                putExtra(RecognizerIntent.EXTRA_ENABLE_LANGUAGE_SWITCH, RecognizerIntent.LANGUAGE_SWITCH_QUICK_RESPONSE)
                putExtra(RecognizerIntent.EXTRA_LANGUAGE_SWITCH_ALLOWED_LANGUAGES, three)
                putExtra(RecognizerIntent.EXTRA_ENABLE_LANGUAGE_DETECTION, true)
                putExtra(RecognizerIntent.EXTRA_LANGUAGE_DETECTION_ALLOWED_LANGUAGES, three)
            }
        }
        sessionAt = System.currentTimeMillis()
        log("session start ($engineUsed, ${from()})")
        try { r.startListening(i) } catch (e: Exception) { log("startListening: $e"); retry(1000) }
    }

    private fun stopSession() {
        main.removeCallbacks(restart)
        val s = sink; sink = null
        try { s?.close() } catch (_: Exception) {}
        rec?.let { try { it.cancel(); it.destroy() } catch (_: Exception) {} }
        rec = null
        try { readEnd?.close() } catch (_: Exception) {}
        readEnd = null
    }

    private val restart = Runnable { startSession() }
    private fun retry(ms: Long) { main.removeCallbacks(restart); if (wantRun) main.postDelayed(restart, ms) }

    private fun listener(r: SpeechRecognizer) = object : RecognitionListener {
        fun mine() = rec === r
        override fun onReadyForSpeech(p: Bundle?) { if (mine()) { log("ready"); if (lines.isEmpty() && live.isEmpty()) status("Listening…") } }
        override fun onBeginningOfSpeech() {}
        override fun onRmsChanged(v: Float) {}
        override fun onBufferReceived(b: ByteArray?) {}
        override fun onEndOfSpeech() {}
        override fun onPartialResults(b: Bundle?) { if (mine()) text(b)?.let { failures = 0; heard(it, false) } }
        override fun onSegmentResults(b: Bundle) { if (mine()) text(b)?.let { failures = 0; heard(it, true) } }
        override fun onResults(b: Bundle?) { if (mine()) { text(b)?.let { heard(it, true) }; retry(50) } }
        override fun onEndOfSegmentedSession() { if (mine()) { log("session ended"); retry(50) } }
        override fun onError(code: Int) {
            if (!mine()) return
            val ran = System.currentTimeMillis() - sessionAt
            log("recogniser error $code (${errName(code)}) after ${ran} ms, $engineUsed")
            if (ran < 1500) failures++
            when (code) {
                SpeechRecognizer.ERROR_LANGUAGE_NOT_SUPPORTED, SpeechRecognizer.ERROR_LANGUAGE_UNAVAILABLE -> {
                    if (engIdx < candidates().size - 1) nextEngine("no ${from()}") else status("German speech pack missing")
                }
                SpeechRecognizer.ERROR_INSUFFICIENT_PERMISSIONS -> status("Jarvis needs the microphone permission")
                else -> if (isAuto() && switchOk && failures >= 3) { switchOk = false; log("language switch off (engine keeps failing)") }
                        else if (failures >= 5) nextEngine("keeps failing")
            }
            if (failures >= 3 && lines.isEmpty()) status("Speech engine: ${errName(code)} (${engineUsed.substringBefore('/').substringAfterLast('.')})")
            retry(if (failures > 6) 3000 else 300)
        }
        override fun onEvent(t: Int, p: Bundle?) {}
        override fun onLanguageDetection(b: Bundle) {
            if (!mine() || !isAuto()) return
            val l = b.getString(SpeechRecognizer.DETECTED_LANGUAGE) ?: return
            val c = clampFrom(l)
            if (c != "auto" && c != autoLang && b.getInt(SpeechRecognizer.LANGUAGE_DETECTION_CONFIDENCE_LEVEL, 0) >= SpeechRecognizer.LANGUAGE_DETECTION_CONFIDENCE_LEVEL_CONFIDENT) {
                autoLang = c; log("language: $c"); prepareTranslator()
            }
        }
    }
    private var switchOk = true

    private fun text(b: Bundle?): String? =
        b?.getStringArrayList(SpeechRecognizer.RESULTS_RECOGNITION)?.firstOrNull()?.trim()?.takeIf { it.isNotEmpty() }

    private fun errName(c: Int) = when (c) {
        1 -> "network timeout"; 2 -> "network"; 3 -> "audio"; 4 -> "server"; 5 -> "client"; 6 -> "speech timeout"
        7 -> "no match"; 8 -> "busy"; 9 -> "permissions"; 10 -> "too many requests"; 11 -> "server disconnected"
        12 -> "language not supported"; 13 -> "language unavailable"; 14 -> "cannot check support"; 15 -> "cannot listen to download events"
        else -> "?"
    }

    // ---------------- translation ----------------
    private var translator: Translator? = null
    private var trKey = ""
    @Volatile var trReady = false

    private fun prepareTranslator() {
        val src = TranslateLanguage.fromLanguageTag(from().substringBefore('-')) ?: TranslateLanguage.GERMAN
        val dst = TranslateLanguage.fromLanguageTag(to().substringBefore('-')) ?: TranslateLanguage.ENGLISH
        val key = "$src>$dst"
        if (key == trKey && (translator != null || src == dst)) return
        if (src == dst) { translator?.close(); translator = null; trKey = key; trReady = false; return }
        translator?.close()
        trKey = key; trReady = false
        val t = Translation.getClient(TranslatorOptions.Builder().setSourceLanguage(src).setTargetLanguage(dst).build())
        translator = t
        t.downloadModelIfNeeded(DownloadConditions.Builder().build())
            .addOnSuccessListener { trReady = true; log("translation model ready ($key)") }
            .addOnFailureListener { log("translation model download failed: ${it.message}") }
    }

    private class Line(val id: Int, val de: String, var en: String, var better: Boolean)
    private val lines = ArrayList<Line>()      // finished sentences shown in the card (newest last)
    private val history = ArrayList<String>()  // German sentences of this call (context for the AI)
    private var lineId = 0
    private var live = ""
    private var liveDe = ""
    private var partialSeq = 0
    private var lastPartialTr = 0L

    private fun heard(de: String, final: Boolean) {
        if (isAuto() && de.any { it in '\u0900'..'\u097F' } && autoLang != "hi-IN") { autoLang = "hi-IN"; log("language: hi-IN (script)"); prepareTranslator() }
        val t = translator
        if (final) {
            log("heard: $de")
            liveDe = ""; live = ""
            ++partialSeq
            val line = Line(++lineId, de, de, false)
            lines.add(line); while (lines.size > 80) lines.removeAt(0)   // the box scrolls; keep the whole call
            render()
            MeetPanel.caption(line.id, line.en, line.de)
            if (sameLang()) { line.better = true; render() }
            else if (t != null && trReady) t.translate(de).addOnSuccessListener { en -> if (!line.better) { line.en = en; render(); MeetPanel.caption(line.id, en, line.de) }; log("→ $en (offline)") }
            improve(line)
            suggestSoon()
        } else {
            liveDe = de; render()
            val now = System.currentTimeMillis()
            if (sameLang()) { live = de; render(); return }
            if (t == null || !trReady || now - lastPartialTr < 250) return
            lastPartialTr = now
            val seq = ++partialSeq
            t.translate(de).addOnSuccessListener { en -> if (seq == partialSeq && liveDe.isNotEmpty()) { live = en; render() } }
        }
    }

    /** They speak the language the owner reads (e.g. English meeting, English captions): show it as it is. */
    private fun sameLang() = from().substring(0, 2) == to()

    /** Finished sentence -> Jarvis server (fast AI model) for a natural translation; replaces the offline draft (~1 s). */
    private fun improve(line: Line) {
        val ctx = history.takeLast(3)
        history.add(line.de); while (history.size > 10) history.removeAt(0)
        if (sameLang()) return
        val cookie = try { android.webkit.CookieManager.getInstance().getCookie(Device.BASE) } catch (_: Exception) { null } ?: return
        val body = JSONObject().put("text", line.de).put("from", if (isAuto()) "auto" else from()).put("to", to()).put("context", JSONArray(ctx)).toString()
        thread(name = "call-ai", isDaemon = true) {
            try {
                val c = (java.net.URL(Device.BASE + "api/translate").openConnection() as java.net.HttpURLConnection).apply {
                    requestMethod = "POST"; doOutput = true; connectTimeout = 3000; readTimeout = 6000
                    setRequestProperty("Cookie", cookie); setRequestProperty("Content-Type", "application/json")
                    setRequestProperty("User-Agent", Device.userAgent(app))
                }
                c.outputStream.use { it.write(body.toByteArray()) }
                if (c.responseCode !in 200..299) { log("AI translate HTTP ${c.responseCode}"); return@thread }
                val r = JSONObject(c.inputStream.bufferedReader().readText())
                val en = r.optString("text").takeIf { r.has("text") && !r.isNull("text") && it.isNotBlank() } ?: return@thread
                main.post { line.en = en; line.better = true; render(); MeetPanel.caption(line.id, en, line.de); log("→ $en (AI, ${r.optInt("ms")} ms)"); suggestSoon() }
            } catch (e: Exception) { log("AI translate: ${e.javaClass.simpleName}") }
        }
    }

    // ---------------- captions (drawn by the Jarvis bubble, left of the orb) ----------------
    private var statusText = ""

    private fun dp(v: Float) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, app.resources.displayMetrics)
    private fun status(s: String) = main.post { statusText = s; render() }

    private var shown = false
    private fun show() { shown = true; render() }

    private fun hide() { if (shown) { shown = false; Bubble.captionsDone() }; Bubble.suggestDone(); sugOff = false; sugPaused = false }

    // ---------------- suggested replies ----------------
    /** On by default together with translation (Settings → Call translate → Suggest replies). */
    private fun suggestOn() = sp().getBoolean("suggest", true)
    private var sugOff = false          // closed with ✕ for this call
    private var sugPaused = false       // ⏸ in the suggestions box
    private var sugSeq = 0
    private val sugRun = Runnable { fetchSuggest() }

    /** A sentence was finished: ask for replies a moment later (several sentences in a row -> one request). */
    /** Suggestions appear in the meeting assistant (MeetPanel), only while it is open and not paused. */
    private fun suggestSoon() {
        if (!wantRun || !suggestOn() || sugPaused || !MeetPanel.wantsSuggestions) return
        main.removeCallbacks(sugRun); main.postDelayed(sugRun, if (kind == "meeting") 350 else 600)
    }

    /** The language they speak (for the replies): the chosen one, or in "Any" the one heard last. */
    private fun theirLang() = from().substring(0, 2)

    private fun notes(): String = listOf(MeetPanel.notes().trim(), if (kind != "meeting") "Phone call." else
        "Online meeting in $meetApp, joined on the owner's phone. Only the other participants are heard." +
            (if (meetTitle.isNotBlank()) " Screen: $meetTitle." else "")).filter { it.isNotEmpty() }.joinToString("\n")

    /** Streamed (NDJSON): each reply shows the moment it is complete (first one ~0.5-1 s after the sentence). */
    private fun fetchSuggest() {
        if (!wantRun || lines.isEmpty() || sugPaused || !MeetPanel.wantsSuggestions) return
        val seq = ++sugSeq
        val pid = MeetPanel.suggestBegin()
        val cookie = try { android.webkit.CookieManager.getInstance().getCookie(Device.BASE) } catch (_: Exception) { null } ?: return
        val ctx = JSONArray(lines.takeLast(8).map { JSONObject().put("src", it.de).put("dst", it.en) })
        val body = JSONObject().put("context", ctx).put("from", theirLang()).put("to", to()).put("notes", notes()).put("stream", true).toString()
        val t0 = System.currentTimeMillis()
        thread(name = "call-suggest", isDaemon = true) {
            val items = ArrayList<Pair<String, String>>()
            var model = ""
            try {
                val c = (java.net.URL(Device.BASE + "api/call/suggest").openConnection() as java.net.HttpURLConnection).apply {
                    requestMethod = "POST"; doOutput = true; connectTimeout = 3000; readTimeout = 12000
                    setRequestProperty("Cookie", cookie); setRequestProperty("Content-Type", "application/json")
                    setRequestProperty("User-Agent", Device.userAgent(app))
                }
                c.outputStream.use { it.write(body.toByteArray()) }
                c.inputStream.bufferedReader().useLines { seqLines ->
                    for (l in seqLines) {
                        if (seq != sugSeq) break
                        val e = try { JSONObject(l) } catch (_: Exception) { continue }
                        val r = e.optJSONObject("reply")
                        if (e.optString("model").isNotEmpty()) model = e.optString("model")
                        if (r != null && r.optString("say").isNotBlank()) {
                            items.add(r.optString("say") to r.optString("meaning"))
                            MeetPanel.suggestSet(pid, items.toList(), model, false)
                        }
                        if (e.optBoolean("done")) break
                    }
                }
                val ms = System.currentTimeMillis() - t0
                log("suggested: ${items.joinToString(" | ") { it.first }} ($ms ms, $model)")
                MeetPanel.suggestSet(pid, items, model.substringAfterLast('/'), true)
            } catch (e: Exception) {
                log("suggest: ${e.javaClass.simpleName}")
                MeetPanel.suggestSet(pid, items, model.substringAfterLast('/'), true)
            }
        }
    }

    private fun render() {
        if (!shown) return
        val src = if (isAuto()) "ANY" else from().substringBefore('-').uppercase(); val dst = to().uppercase()
        val head = if (kind == "meeting") "${meetApp.uppercase().take(24)} · $src → $dst" + if (capMethod == "mic") " · MIC" else ""
                   else "CALL TRANSLATE · $src → $dst"
        val sb = android.text.SpannableStringBuilder()
        fun part(t: String, alpha: Int) {
            if (sb.isNotEmpty()) sb.append('\n')
            val st = sb.length; sb.append(t)
            sb.setSpan(android.text.style.ForegroundColorSpan(Color.argb(alpha, 255, 255, 255)), st, sb.length, 0)
        }
        lines.forEach { part(it.en, if (it.better) 255 else 200) }
        if (live.isNotEmpty()) part("$live …", 150)
        if (sb.isEmpty()) part(statusText.ifEmpty { "Waiting for them to speak…" }, 150)
        Bubble.captions(app, head, sb, liveDe, { stop("closed") }, { MeetPanel.toggle() })
    }

    // ---------------- remote control / diagnostics ----------------
    fun status(): JSONObject {
        val services = JSONArray()
        try {
            app.packageManager.queryIntentServices(Intent("android.speech.RecognitionService"), 0)
                .forEach { services.put(it.serviceInfo.packageName + "/" + it.serviceInfo.name) }
        } catch (_: Exception) {}
        return JSONObject()
            .put("enabled", enabled()).put("running", wantRun).put("reason", reason)
            .put("helper", helperState()).put("paired", ShellHelper.paired()).put("canToggleDebugging", ShellHelper.canToggle())
            .put("audioBytes", bytesIn).put("level", level)
            .put("engine", engine()).put("engineUsed", engineUsed).put("candidates", JSONArray(candidates()))
            .put("onDeviceAvailable", try { SpeechRecognizer.isOnDeviceRecognitionAvailable(app) } catch (_: Exception) { false })
            .put("recognitionServices", services)
            .put("from", from()).put("lang", fromPref()).put("to", to()).put("translatorReady", trReady)
            .put("overlay", Settings.canDrawOverlays(app)).put("a11yOverlay", ScreenReader.instance != null)
            .put("lines", JSONArray(lines.map { JSONObject().put("de", it.de).put("en", it.en).put("ai", it.better) }))
            .put("mode", askMode()).put("suggest", suggestOn()).put("inCall", inCall).put("live", live).put("liveDe", liveDe)
            .put("kind", kind).put("meet", meetOn()).put("voip", voipMode()).put("capture", capMethod)
            .put("meeting", JSONObject().put("active", meeting).put("app", meetApp).put("pkg", meetPkg).put("title", meetTitle)
                .put("comm", comm).put("voicePlayback", vcPlaying).put("helperSeesVoice", vcHelper ?: JSONObject.NULL)
                .put("dismissed", meetDismissed).put("autoLang", autoLang).put("suggestPaused", sugPaused))
            .put("log", JSONArray(synchronized(logs) { logs.toList() }))
    }

    fun set(a: JSONObject) {
        val e = sp().edit()
        if (a.has("on")) e.putBoolean("on", a.optBoolean("on"))
        if (a.has("from")) e.putString("from", clampFrom(a.optString("from")))
        if (a.has("to")) e.putString("to", a.optString("to").take(2).let { if (it == "de" || it == "hi") it else "en" })
        if (a.has("meet")) e.putBoolean("meet", a.optBoolean("meet"))
        if (a.has("voip")) e.putString("voip", a.optString("voip").takeIf { it in listOf("auto", "render", "loop", "mic") } ?: "auto")
        if (a.has("engine")) e.putString("engine", a.optString("engine"))
        if (a.has("source")) e.putInt("source", a.optInt("source"))
        if (a.has("mode")) e.putString("mode", a.optString("mode"))
        if (a.has("suggest")) e.putBoolean("suggest", a.optBoolean("suggest"))
        e.apply()
        main.post { prepareTranslator() }
    }
}
