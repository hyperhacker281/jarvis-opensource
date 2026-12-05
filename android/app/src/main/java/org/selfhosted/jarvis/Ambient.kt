package org.selfhosted.jarvis

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.media.AudioFormat
import android.media.AudioManager
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.speech.RecognitionListener
import android.speech.RecognizerIntent
import android.speech.SpeechRecognizer
import org.json.JSONArray
import org.json.JSONObject
import java.io.OutputStream
import kotlin.concurrent.thread

/**
 * Listening memory (owner's wish, 2026-11-17): while on, speech around the phone is transcribed ON the phone
 * (Google's offline recogniser, fed from the "Hey Jarvis" microphone — no second recording) and only the text is
 * sent to the owner's Jarvis server (7-day memory, nightly summaries). Nothing is acted on by itself.
 *  - the recogniser only runs while someone is talking (simple voice-activity check), to save battery
 *  - paused during phone calls and while Jarvis itself is listening / talking (the detector is paused then)
 *  - no audio is ever stored
 *  - "phone audio" (setting "media", default on): what the phone itself plays (YouTube, music, videos — also on
 *    headphones) is captured by Jarvis' shell helper (PLAY, Android 13+) and mixed into the microphone frames, so both
 *    are heard at once. Each stream has its own voice-activity check (continuous media can't become the room's noise
 *    floor), and every transcript line says where the speech came from: room, media or both.
 */
object Ambient {
    private const val RATE = 16_000
    private val main = Handler(Looper.getMainLooper())
    private lateinit var app: Context
    private fun sp() = app.getSharedPreferences("ambient", 0)
    fun on(ctx: Context) = ctx.getSharedPreferences("ambient", 0).getBoolean("on", false)
    private fun lang() = sp().getString("lang", "en-IN") ?: "en-IN"
    private fun media() = sp().getBoolean("media", true)

    private val logs = ArrayDeque<String>()
    private fun log(s: String) = synchronized(logs) {
        logs.addLast(java.text.SimpleDateFormat("HH:mm:ss", java.util.Locale.US).format(java.util.Date()) + " " + s)
        while (logs.size > 60) logs.removeFirst()
    }

    private var inited = false
    fun init(ctx: Context) {
        if (inited) return
        inited = true
        app = ctx.applicationContext
        ShellHelper.init(app)
        WakeWord.tap = { pcm -> feed(pcm) }
        main.postDelayed(uploadRun, 30_000)
        if (on(app)) scheduleBeat()
        thread(name = "ambient-play", isDaemon = true) { playLoop() }
    }

    fun setMedia(ctx: Context, on: Boolean) {
        init(ctx)
        sp().edit().putBoolean("media", on).apply()
        log(if (on) "phone audio on" else "phone audio off")
        LinkService.instance?.refreshNotification()
    }

    /** For the notification: room + phone audio right now. */
    fun hearsPhone() = deviceAudio == "on" && ::app.isInitialized && media()

    fun set(ctx: Context, on: Boolean) {
        init(ctx)
        sp().edit().putBoolean("on", on).apply()
        log(if (on) "on" else "off")
        noRoomAnswers = 0; failedBeats = 0; setRoomPaused(false, if (on) "memory on" else "memory off")
        lastBeatOk = System.currentTimeMillis()
        if (on) scheduleBeat() else cancelBeat()
        if (!on) { finalBeat = true; main.post { endSession(); upload() } }
        LinkService.instance?.let { s -> s.main.post {
            s.goForeground(); s.updateWake(); s.refreshNotification()
            // the microphone service can only start while Jarvis is in front: flash the invisible helper screen if needed
            if (on && !s.micOn) try {
                app.startActivity(Intent(app, MicActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION))
                s.main.postDelayed({ s.updateWake(); s.refreshNotification() }, 800)
            } catch (e: Exception) { log("mic activity: $e") }
        } }
    }

    // ---------------- voice activity (runs on the wake-word thread, 80 ms frames) ----------------
    private var noise = 150.0
    private val hist = DoubleArray(250)      // 20 s of 80 ms frames
    private var histPos = 0
    private var histN = 0
    private var lastSpeech = 0L
    private var sessionStart = 0L
    @Volatile private var sink: OutputStream? = null
    @Volatile private var starting = false
    private val preroll = ArrayDeque<ByteArray>()          // ~0.7 s before speech starts
    private val pending = ArrayDeque<ByteArray>()          // audio while the recogniser is starting
    private var frames = 0
    @Volatile private var inCall = false
    @Volatile private var lastFeed = 0L

    /** Where the speech of one recognition session came from (frames with speech per stream). */
    private class Src {
        @Volatile var room = 0; @Volatile var media = 0
        @Volatile var segRoom = 0; @Volatile var segMedia = 0
        /** Label for the newest result: counts since the previous result of this session, else the whole session. */
        fun take(): String {
            val seg = segRoom + segMedia > 0
            val r = if (seg) segRoom else room
            val m = if (seg) segMedia else media
            segRoom = 0; segMedia = 0
            return when { r >= 3 && m >= 3 -> "both"; m > r -> "media"; else -> "room" }
        }
    }
    @Volatile private var cur = Src()

    // the phone's own playback has its own level history, so a film or music can't raise the room's floor
    private var mNoise = 0.0
    private val mHist = DoubleArray(250)
    private var mHistPos = 0
    private var mHistN = 0
    private var mFrames = 0

    private fun feed(pcm: ShortArray) {
        if (!::app.isInitialized) return
        lastFeed = System.currentTimeMillis()          // the microphone runs (also used by the wake guard's phone audio)
        if (!on(app)) return
        if (frames++ % 12 == 0) inCall = callNow()
        if (inCall) { if (sink != null) main.post { endSession() }; return }
        val m = takeMedia(pcm.size)
        // the laptop records the room (at home): the microphone is not transcribed, only the phone's own sound
        val paused = roomPaused
        if (paused && m == null) { if (sink != null) main.post { endSession() }; return }
        var roomSpeech = false
        if (!paused) {
            var sq = 0.0
            for (v in pcm) sq += v.toDouble() * v
            val rms = Math.sqrt(sq / pcm.size)
            // room level = the quiet moments of the last ~20 s (10th percentile). A movie or TV has pauses between
            // lines, so its dialogue still counts as speech (the old rising average learned the movie as "noise")
            hist[histPos] = rms; histPos = (histPos + 1) % hist.size; if (histN < hist.size) histN++
            if (frames % 25 == 0 && histN >= 25) noise = hist.copyOf(histN).sorted()[histN / 10]
            roomSpeech = rms > maxOf(180.0, noise * 2.0)
        }
        // phone audio: same check on its own stream, then summed into the microphone frame (clipped)
        var mediaSpeech = false
        val mix = if (m == null) pcm else if (paused) m.also { mediaSpeech = mediaVad(it) } else {
            mediaSpeech = mediaVad(m)
            ShortArray(pcm.size) { i -> (pcm[i] + m[i]).coerceIn(-32768, 32767).toShort() }
        }
        val speech = roomSpeech || mediaSpeech
        val now = System.currentTimeMillis()
        val bytes = ByteArray(mix.size * 2).also { b -> for (i in mix.indices) { b[2 * i] = mix[i].toByte(); b[2 * i + 1] = (mix[i].toInt() shr 8).toByte() } }
        if (speech) lastSpeech = now
        val s = sink
        if (speech && sink == null && !starting) cur = Src()      // a new stretch of speech starts below
        if (speech) cur.let { c -> if (roomSpeech) { c.room++; c.segRoom++ }; if (mediaSpeech) { c.media++; c.segMedia++ } }
        when {
            s != null -> {
                try { s.write(bytes) } catch (_: Exception) { sink = null }
                if (now - lastSpeech > 4000 || now - sessionStart > 55_000) main.post { endSession() }   // 4 s: whole sentences, not single words
            }
            starting -> synchronized(pending) { pending.addLast(bytes); while (pending.size > 60) pending.removeFirst() }
            speech -> {
                starting = true
                synchronized(pending) { pending.clear(); pending.addAll(preroll); pending.addLast(bytes) }
                main.post { startSession() }
            }
            else -> { preroll.addLast(bytes); while (preroll.size > 9) preroll.removeFirst() }
        }
    }

    private fun mediaVad(m: ShortArray): Boolean {
        var mq = 0.0
        for (v in m) mq += v.toDouble() * v
        val mrms = Math.sqrt(mq / m.size)
        mHist[mHistPos] = mrms; mHistPos = (mHistPos + 1) % mHist.size; if (mHistN < mHist.size) mHistN++
        if (mFrames++ % 25 == 0 && mHistN >= 25) mNoise = mHist.copyOf(mHistN).sorted()[mHistN / 10]
        return mrms > maxOf(180.0, mNoise * 2.0)
    }

    // ---------------- room recorder: phone or laptop (owner, 2026-11-18) ----------------
    /** The brain said the laptop records the room (same answer twice): no room transcription here, saves battery. */
    @Volatile var roomPaused = false; private set
    private var noRoomAnswers = 0
    private var failedBeats = 0

    private fun roomAnswer(room: Boolean?) {        // null = the brain could not be reached
        if (room == null) { failedBeats++; if (failedBeats >= 2) setRoomPaused(false, "brain unreachable"); return }
        failedBeats = 0
        if (room) { noRoomAnswers = 0; setRoomPaused(false, "phone records the room") }
        else if (++noRoomAnswers >= 2) setRoomPaused(true, "laptop records the room")
    }

    private fun setRoomPaused(p: Boolean, why: String) {
        if (p == roomPaused) return
        roomPaused = p
        log(if (p) "room paused: $why" else "room resumed: $why")
        if (p) main.post { if (sink != null) endSession() }
        LinkService.instance?.refreshNotification()
    }

    // ---------------- on-device recognition of one stretch of speech ----------------
    private const val GOOGLE = "com.google.android.tts/com.google.android.apps.speech.tts.googletts.service.GoogleTTSRecognitionService"
    private var rec: SpeechRecognizer? = null
    private var readEnd: ParcelFileDescriptor? = null
    private var switchOk = true
    /** 0 = Speech Services by Google, 1 = Android's on-device recogniser, 2 = default; moves on when a language is missing. */
    private var engine = 0
    private var hardErrors = 0
    var sessions = 0; private set

    private fun startSession() {
        if (!on(app)) { starting = false; return }
        endSession()
        val r = try {
            val installed = app.packageManager.queryIntentServices(Intent("android.speech.RecognitionService"), 0).any { "${it.serviceInfo.packageName}/${it.serviceInfo.name}" == GOOGLE }
            if (engine == 0 && !installed) engine = 1
            if (engine == 1 && !SpeechRecognizer.isOnDeviceRecognitionAvailable(app)) engine = 2
            when (engine) {
                0 -> SpeechRecognizer.createSpeechRecognizer(app, ComponentName.unflattenFromString(GOOGLE))
                1 -> SpeechRecognizer.createOnDeviceSpeechRecognizer(app)
                else -> SpeechRecognizer.createSpeechRecognizer(app)
            }
        } catch (e: Exception) { log("recogniser: $e"); starting = false; return }
        rec = r
        val src = cur
        val (read, write) = ParcelFileDescriptor.createPipe()
        readEnd = read
        val out = ParcelFileDescriptor.AutoCloseOutputStream(write)
        r.setRecognitionListener(object : RecognitionListener {
            fun mine() = rec === r
            override fun onReadyForSpeech(p: Bundle?) {}
            override fun onBeginningOfSpeech() {}
            override fun onRmsChanged(v: Float) {}
            override fun onBufferReceived(b: ByteArray?) {}
            override fun onEndOfSpeech() {}
            override fun onPartialResults(b: Bundle?) {}
            override fun onSegmentResults(b: Bundle) { hardErrors = 0; text(b, src) }
            override fun onResults(b: Bundle?) { hardErrors = 0; text(b, src); if (mine()) cleanup() }
            override fun onEndOfSegmentedSession() { if (mine()) cleanup() }
            override fun onError(code: Int) {
                if (code == SpeechRecognizer.ERROR_LANGUAGE_NOT_SUPPORTED || code == SpeechRecognizer.ERROR_LANGUAGE_UNAVAILABLE) {
                    if (switchOk) { switchOk = false; log("language switch not supported, using ${lang()} only") }
                    else if (engine < 2) { engine++; switchOk = true; log("${lang()} missing in this recogniser, trying engine $engine") }
                }
                if (code != SpeechRecognizer.ERROR_NO_MATCH && code != SpeechRecognizer.ERROR_SPEECH_TIMEOUT) log("recogniser error $code")
                // 9 (permission) / 11 (service gone) / 8 (busy) — seen when a recogniser refuses a background caller,
                // e.g. with the screen locked: after 3 in a row try the next engine (the next speech starts a new session)
                if (code == SpeechRecognizer.ERROR_INSUFFICIENT_PERMISSIONS || code == SpeechRecognizer.ERROR_SERVER_DISCONNECTED || code == SpeechRecognizer.ERROR_RECOGNIZER_BUSY) {
                    if (++hardErrors >= 3) { hardErrors = 0; engine = (engine + 1) % 3; switchOk = true; log("recogniser keeps failing ($code), trying engine $engine") }
                }
                if (mine()) cleanup()
            }
            override fun onEvent(t: Int, p: Bundle?) {}
        })
        val i = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH).apply {
            putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            putExtra(RecognizerIntent.EXTRA_LANGUAGE, lang())
            putExtra(RecognizerIntent.EXTRA_PREFER_OFFLINE, true)
            putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE, read)
            putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE_CHANNEL_COUNT, 1)
            putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE_ENCODING, AudioFormat.ENCODING_PCM_16BIT)
            putExtra(RecognizerIntent.EXTRA_AUDIO_SOURCE_SAMPLING_RATE, RATE)
            putExtra(RecognizerIntent.EXTRA_SEGMENTED_SESSION, RecognizerIntent.EXTRA_AUDIO_SOURCE)
            putExtra(RecognizerIntent.EXTRA_CALLING_PACKAGE, app.packageName)
            if (switchOk && android.os.Build.VERSION.SDK_INT >= 34) {
                // the owner speaks English; German comes from TV / people around him
                putExtra(RecognizerIntent.EXTRA_ENABLE_LANGUAGE_SWITCH, RecognizerIntent.LANGUAGE_SWITCH_BALANCED)
                // the owner uses English, German and Hindi (he installed all three offline packs, 2026-11-17)
                putExtra(RecognizerIntent.EXTRA_LANGUAGE_SWITCH_ALLOWED_LANGUAGES, ArrayList(listOf(lang(), "en-IN", "de-DE", "hi-IN").distinct()))
            }
        }
        sessionStart = System.currentTimeMillis()
        try { r.startListening(i) } catch (e: Exception) { log("start: $e"); cleanup(); starting = false; return }
        synchronized(pending) { try { pending.forEach { out.write(it) } } catch (_: Exception) {}; pending.clear() }
        sink = out
        starting = false
        sessions++
    }

    /** Speech stopped: close the audio so the recogniser finishes this stretch (results still arrive). */
    private fun endSession() {
        val s = sink; sink = null
        try { s?.close() } catch (_: Exception) {}
        main.removeCallbacks(forceClean); main.postDelayed(forceClean, 8000)
    }

    private val forceClean = Runnable { if (sink == null) cleanup() }

    private fun cleanup() {
        rec?.let { try { it.destroy() } catch (_: Exception) {} }
        rec = null
        try { readEnd?.close() } catch (_: Exception) {}
        readEnd = null
    }

    // ---------------- results -> server ----------------
    private val queue = ArrayList<JSONObject>()
    var lastText = ""; private set

    private fun text(b: Bundle?, src: Src) {
        val t = b?.getStringArrayList(SpeechRecognizer.RESULTS_RECOGNITION)?.firstOrNull()?.trim() ?: return
        if (t.length < 2) return
        lastText = t
        synchronized(queue) {
            queue.add(JSONObject().put("at", System.currentTimeMillis()).put("text", t).put("src", src.take()))
            while (queue.size > 1000) queue.removeAt(0)
            if (queue.size >= 8) main.post { upload() }
        }
    }

    private val uploadRun = object : Runnable {
        override fun run() { failSafe(); upload(); main.postDelayed(this, 30_000) }
    }

    // ---------------- heartbeat that survives CPU sleep (2026-11-21) ----------------
    // Handler delays use uptime, which stops while the CPU sleeps; with the room paused nothing keeps the CPU awake, so
    // the 30 s loop above stalled for over an hour. An inexact while-idle wakeup alarm (~60 s, no exact-alarm permission)
    // runs the heartbeat too, holding a short partial wake lock until the request is done.
    @Volatile private var lastBeatOk = System.currentTimeMillis()   // wall clock: keeps running while the CPU sleeps
    private const val BEAT_ACTION = "org.selfhosted.jarvis.AMBIENT_BEAT"

    private fun beatIntent(ctx: Context) = android.app.PendingIntent.getBroadcast(
        ctx, 4711, Intent(ctx, BeatReceiver::class.java).setAction(BEAT_ACTION),
        android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_IMMUTABLE)

    private fun scheduleBeat() {
        try {
            app.getSystemService(android.app.AlarmManager::class.java).setAndAllowWhileIdle(
                android.app.AlarmManager.RTC_WAKEUP, System.currentTimeMillis() + 60_000, beatIntent(app))
        } catch (e: Exception) { log("beat alarm: $e") }
    }

    private fun cancelBeat() {
        try { app.getSystemService(android.app.AlarmManager::class.java).cancel(beatIntent(app)) } catch (_: Exception) {}
    }

    /** Room paused but the brain has not answered for 3 min (e.g. phone asleep, brain gone): record the room again. */
    private fun failSafe() {
        if (roomPaused && System.currentTimeMillis() - lastBeatOk > 180_000) {
            noRoomAnswers = 0; setRoomPaused(false, "no answer from brain")
        }
    }

    /** The wakeup alarm fired (main thread). */
    private fun alarmBeat(ctx: Context, release: () -> Unit) {
        init(ctx)
        if (!on(app)) { cancelBeat(); release(); return }
        scheduleBeat()
        failSafe()
        if (System.currentTimeMillis() - lastBeatOk < 20_000) { release(); return }   // the Handler loop just did it
        upload(release)
    }

    /** "ambient.beat": the brain asks for a heartbeat right now (e.g. the laptop stopped answering). */
    fun beatNow(ctx: Context) { init(ctx); failSafe(); upload() }

    class BeatReceiver : android.content.BroadcastReceiver() {
        override fun onReceive(ctx: Context, intent: Intent) {
            if (intent.action != BEAT_ACTION) return
            val wl = ctx.getSystemService(android.os.PowerManager::class.java)
                .newWakeLock(android.os.PowerManager.PARTIAL_WAKE_LOCK, "jarvis:ambient-beat")
            wl.acquire(15_000)
            val pr = goAsync()
            val once = java.util.concurrent.atomic.AtomicBoolean(false)
            val release: () -> Unit = { if (once.compareAndSet(false, true)) { try { if (wl.isHeld) wl.release() } catch (_: Exception) {}; try { pr.finish() } catch (_: Exception) {} } }
            try { alarmBeat(ctx, release) } catch (_: Exception) { release() }
        }
    }

    @Volatile private var finalBeat = false          // memory was switched off: one last heartbeat with on:false
    @Volatile private var roomRole = ""

    /**
     * Every 30 s while listening memory is on (a heartbeat even without text): the brain decides which device records
     * the room when phone and laptop are together (same Wi-Fi / same sound). The phone always stays the room recorder.
     */
    private fun upload(done: (() -> Unit)? = null) {
        val isOn = on(app)
        val batch = synchronized(queue) { ArrayList(queue).also { queue.clear() } }
        if (batch.isEmpty() && !isOn && !finalBeat) { done?.invoke(); return }
        val cookie = try { android.webkit.CookieManager.getInstance().getCookie(Device.BASE) } catch (_: Exception) { null }
        if (cookie.isNullOrEmpty()) { synchronized(queue) { queue.addAll(0, batch) }; if (isOn) roomAnswer(null); done?.invoke(); return }
        if (!isOn) finalBeat = false
        val roomOn = isOn && !roomPaused && !inCall && System.currentTimeMillis() - lastFeed < 5000
        val body = JSONObject().put("device", Prefs.deviceId(app)).put("items", JSONArray(batch))
            .put("on", isOn).put("roomOn", roomOn).put("net", net()).toString()
        thread(name = "ambient-up", isDaemon = true) {
            try {
                val c = (java.net.URL(Device.BASE + "api/ambient").openConnection() as java.net.HttpURLConnection).apply {
                    requestMethod = "POST"; doOutput = true; connectTimeout = 5000; readTimeout = 10000
                    setRequestProperty("Cookie", cookie); setRequestProperty("Content-Type", "application/json")
                    setRequestProperty("User-Agent", Device.userAgent(app))
                }
                c.outputStream.use { it.write(body.toByteArray()) }
                if (c.responseCode !in 200..299) throw java.io.IOException("HTTP ${c.responseCode}")
                try {
                    val r = JSONObject(c.inputStream.bufferedReader().readText())
                    val room = r.optBoolean("room", true)
                    val why = (if (room) "room: " else "no room: ") + r.optString("why")
                    if (why != roomRole) { roomRole = why; log(why) }
                    lastBeatOk = System.currentTimeMillis()
                    if (isOn) main.post { roomAnswer(room) }
                } catch (_: Exception) { lastBeatOk = System.currentTimeMillis(); if (isOn) main.post { roomAnswer(true) } }
            } catch (e: Exception) {
                log("upload: ${e.message}")
                if (isOn) main.post { roomAnswer(null) }
                synchronized(queue) { queue.addAll(0, batch); while (queue.size > 1000) queue.removeAt(0) }
            } finally { done?.let { d -> main.post { d() } } }
        }
    }

    /** Wi-Fi this phone is on (not Tailscale): IPv4, plus SSID/BSSID when Android lets Jarvis see them. {} = no Wi-Fi. */
    private var ssidCache: Pair<Long, Pair<String, String>>? = null   // network handle -> (ssid, bssid)
    private fun net(): JSONObject {
        val o = JSONObject()
        try {
            val cm = app.getSystemService(android.net.ConnectivityManager::class.java)
            @Suppress("DEPRECATION")
            val wifi = cm.allNetworks.firstOrNull { n ->
                cm.getNetworkCapabilities(n)?.let { it.hasTransport(android.net.NetworkCapabilities.TRANSPORT_WIFI) && !it.hasTransport(android.net.NetworkCapabilities.TRANSPORT_VPN) } == true
            } ?: return o
            cm.getLinkProperties(wifi)?.linkAddresses?.map { it.address }?.firstOrNull { it is java.net.Inet4Address && !it.isLoopbackAddress }
                ?.let { o.put("ip", it.hostAddress) }
            // SSID/BSSID need location permission + location on (and Android may hide them in the background):
            // remember the last real values for this exact Wi-Fi connection (the handle changes on every reconnect)
            @Suppress("DEPRECATION")
            val wi = app.applicationContext.getSystemService(android.net.wifi.WifiManager::class.java).connectionInfo
            val ssid = wi?.ssid?.trim('"')?.takeIf { it.isNotBlank() && it != "<unknown ssid>" && it != "0x" } ?: ""
            val bssid = wi?.bssid?.takeIf { it != "02:00:00:00:00:00" && it != "00:00:00:00:00:00" } ?: ""
            val h = wifi.networkHandle
            if (ssid.isNotEmpty() || bssid.isNotEmpty()) ssidCache = h to (ssid to bssid)
            val (cs, cb) = ssidCache?.takeIf { it.first == h }?.second ?: ("" to "")
            (ssid.ifEmpty { cs }).takeIf { it.isNotEmpty() }?.let { o.put("ssid", it) }
            (bssid.ifEmpty { cb }).takeIf { it.isNotEmpty() }?.let { o.put("bssid", it) }
        } catch (e: Exception) { log("net: ${e.message}") }
        return o
    }

    // ---------------- phone audio: what the phone itself plays, from the shell helper ----------------
    private val ring = ShortArray(6400)            // newest 0.4 s; older audio is dropped so the mix stays in step
    private var ringPos = 0
    private var ringN = 0
    @Volatile private var deviceAudio = "off"

    private fun callNow() = try { app.getSystemService(AudioManager::class.java).mode != AudioManager.MODE_NORMAL } catch (_: Exception) { false }

    /** The capture only runs while listening memory is actually listening (mic frames arrive), not in calls. */
    /** Also for "Hey Jarvis": the wake guard runs the wake model on the phone's own sound (WakeGuard). */
    private fun wantPlay(): String? = when {
        !(on(app) && media()) && !(Prefs.wake(app) && WakeGuard.deviceOn(app)) -> if (!on(app) && !Prefs.wake(app)) "off" else "off (setting)"
        callNow() -> "paused (call)"
        System.currentTimeMillis() - lastFeed > 30_000 -> "paused (microphone off)"
        else -> null
    }

    private fun push(b: ByteArray, n: Int) = synchronized(ring) {
        var i = 0
        while (i + 1 < n) {
            ring[(ringPos + ringN) % ring.size] = ((b[i].toInt() and 0xff) or (b[i + 1].toInt() shl 8)).toShort()
            if (ringN < ring.size) ringN++ else ringPos = (ringPos + 1) % ring.size
            i += 2
        }
    }

    /** Up to n samples of phone audio (zero-padded), or null when none is coming in. */
    private fun takeMedia(n: Int): ShortArray? = synchronized(ring) {
        if (deviceAudio != "on") { ringN = 0; return null }
        val out = ShortArray(n)
        val k = minOf(n, ringN)
        for (i in 0 until k) out[i] = ring[(ringPos + i) % ring.size]
        ringPos = (ringPos + k) % ring.size; ringN -= k
        out
    }

    private fun playLoop() {
        var backoff = 2000L
        var lastEnsure = 0L
        val buf = ByteArray(3200)
        while (true) {
            try {
                val why = wantPlay()
                if (why != null) { setDevice(why); Thread.sleep(1000); continue }
                val v = ShellHelper.ping()
                if (v != ShellHelper.HELPER_VERSION) {
                    setDevice(if (v == 0) "helper not running" else "helper outdated (v$v)")
                    // an old helper (after an app update) or none: (re)start it now and then, like call translate does
                    val now = System.currentTimeMillis()
                    if (ShellHelper.paired() && ShellHelper.canToggle() && now - lastEnsure > 30 * 60_000L) { lastEnsure = now; ShellHelper.ensure("listening memory") }
                    Thread.sleep(backoff); backoff = minOf(backoff * 2, 60_000L); continue
                }
                setDevice("connecting")
                val sock = ShellHelper.play()
                try {
                    sock.soTimeout = 1000
                    val inp = sock.getInputStream()
                    var odd = -1
                    var checked = System.currentTimeMillis()
                    setDevice("on")
                    backoff = 2000L
                    while (true) {
                        val n = try { inp.read(buf, 1, buf.size - 1) } catch (_: java.net.SocketTimeoutException) { 0 }
                        if (n < 0) throw java.io.IOException("helper closed the stream")
                        if (n > 0) {
                            // keep 16-bit samples aligned across reads
                            var start = 1; var len = n
                            if (odd >= 0) { buf[0] = odd.toByte(); start = 0; len = n + 1; odd = -1 }
                            if (len % 2 == 1) { odd = buf[start + len - 1].toInt() and 0xff; len-- }
                            val data = if (start == 0) buf else buf.copyOfRange(1, 1 + len)
                            if (on(app) && media()) push(data, len)
                            WakeGuard.deviceFeed(data, len)
                        }
                        val now = System.currentTimeMillis()
                        if (now - checked > 1000) {
                            checked = now
                            val stop = wantPlay()
                            if (stop != null) { setDevice(stop); break }
                        }
                    }
                } finally { try { sock.close() } catch (_: Exception) {}; WakeGuard.deviceClosed() }
            } catch (e: InterruptedException) { return
            } catch (e: Exception) {
                setDevice("error: ${e.message}")
                try { Thread.sleep(backoff) } catch (_: InterruptedException) { return }
                backoff = minOf(backoff * 2, 60_000L)
            }
        }
    }

    private fun setDevice(s: String) {
        if (s == deviceAudio) return
        val wasOn = deviceAudio == "on"
        deviceAudio = s
        if (s == "on" || wasOn || s.startsWith("error") || s.startsWith("helper")) log("phone audio: $s")
        if (s == "on" || wasOn) LinkService.instance?.refreshNotification()
    }

    fun status(): JSONObject = JSONObject()
        .put("roomRole", roomRole).put("roomPaused", roomPaused).put("net", if (::app.isInitialized) net() else JSONObject())
        .put("on", ::app.isInitialized && on(app)).put("lang", if (::app.isInitialized) lang() else "")
        .put("media", ::app.isInitialized && media()).put("deviceAudio", deviceAudio).put("mediaNoise", mNoise.toInt())
        .put("languageSwitch", switchOk).put("engine", engine).put("sessions", sessions).put("queued", synchronized(queue) { queue.size })
        .put("lastText", lastText).put("noise", noise.toInt()).put("recognising", sink != null)
        .put("log", JSONArray(synchronized(logs) { logs.toList() }))

    fun setLang(l: String) { sp().edit().putString("lang", l).apply(); switchOk = true; engine = 0 }
}
