package org.selfhosted.jarvis

import android.Manifest
import android.app.AlarmManager
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.media.AudioManager
import android.net.ConnectivityManager
import android.net.Network
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.provider.Settings
import android.util.Log
import android.webkit.CookieManager
import org.json.JSONObject
import java.io.BufferedReader
import java.io.IOException
import java.io.InputStreamReader
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/**
 * Foreground service (NATIVE.md section 2): keeps one Server-Sent Events link to the brain, runs the actions it
 * receives through the same code as the page bridge (Actions), and posts the results back.
 * Optionally ("Hey Jarvis") it also runs the low-power openWakeWord detector (WakeWord) on its own thread; only
 * then does it hold the microphone foreground-service type. The detector hands the microphone to the page's command
 * recognition (Ear) whenever that runs, and stays off for a while after each wake.
 *
 * Type: specialUse (+ microphone). Android 15 does not let a dataSync service start from BOOT_COMPLETED and stops
 * dataSync services after 6 hours a day, which would break an always-on link.
 */
class LinkService : Service(), Host {
    companion object {
        /** Set by the page (bridge action "speaking"): Jarvis' own voice is playing, don't score it. Music is still scored. */
        @Volatile var pageTalking = false
            set(v) { field = v; WakeGuard.talking(v) }
        private const val CH_LINK = "link"
        private const val CH_WAKE = "wake"
        private const val CH_TAP = "tap"
        private const val ID_LINK = 1
        private const val ID_WAKE = 2
        private const val ID_TAP = 3

        @Volatile var instance: LinkService? = null
        @Volatile var connected = false

        fun start(ctx: Context) {
            try { ctx.startForegroundService(Intent(ctx, LinkService::class.java)) }
            catch (e: Exception) { Log.w("Jarvis", "could not start the link service", e) }
        }

        /** The activity came to the front or left it. */
        fun uiChanged() { instance?.let { s -> s.main.post {
            // started in the background (boot, swipe-away restart): Android refused the microphone type; take it now
            if (MainActivity.visible && Prefs.wake(s) && !s.micOn) s.goForeground()
            if (MainActivity.visible && s.headless.active) s.headless.finish()   // opened Jarvis: the page takes over
            s.updateWake()
        } } }

        /** Main thread. The page's recognizer (Ear) starts or ends: the wake detector frees the mic first. */
        fun earBusy(busy: Boolean) { instance?.let { s -> s.earBusy = busy; s.updateWake() } }

        /** Main thread. The page sent listen.stop: the command is over, listen for "Hey Jarvis" again. */
        fun listenStopped() { instance?.let { s -> s.holdUntil = 0L; s.earBusy = false; s.updateWake() } }

        /** How long after a wake the detector waits for the command (unless listen.stop comes first). */
        private const val HOLD_MS = 15_000L

        /** A place was just saved ("this is home"): check where we are now without telling the brain we "arrived". */
        fun placeSaved() { instance?.let { s -> s.main.post { s.cur = Places.match(s, Places.current(s)); Places.setLastPlace(s, s.cur) } } }

        /** After signing in: connect now instead of waiting. */
        fun reconnectIfDown() { instance?.let { s -> if (!connected) s.reconnectNow() } }
    }

    val main = Handler(Looper.getMainLooper())
    override val ctx: Context get() = this
    private val io = Executors.newSingleThreadExecutor()
    @Volatile private var running = true
    @Volatile private var conn: HttpURLConnection? = null
    private var loop: Thread? = null
    private val lock = Object()
    @Volatile private var wakeEarly = false
    private var status = "Connecting…"
    var micOn = false
        private set
    private var detector: WakeWord? = null
    private var earBusy = false
    private var holdUntil = 0L
    private var wakeFailures = 0
    private var wakes = 0
    private var netCallback: ConnectivityManager.NetworkCallback? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        instance = this
        // 2026-11-17: the owner wants Jarvis always on screen: pin the bubble once even if it was hidden before
        if (Prefs.once(this, "bubble_always")) Bubble.show(this)
        if (Bubble.wanted(this)) Bubble.show(this)
        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel(CH_LINK, "Background link", NotificationManager.IMPORTANCE_LOW).apply {
            description = "Shown while Jarvis stays connected so your other devices can use this phone"; setShowBadge(false)
        })
        nm.createNotificationChannel(NotificationChannel(CH_WAKE, "Hey Jarvis", NotificationManager.IMPORTANCE_HIGH).apply {
            description = "Brings Jarvis up when you say “Hey Jarvis”"; setSound(null, null)
        })
        nm.createNotificationChannel(NotificationChannel(CH_TAP, "Needs a tap", NotificationManager.IMPORTANCE_HIGH).apply {
            description = "When something Jarvis was asked to do needs one tap on the phone"
        })
        goForeground()
        val cm = getSystemService(ConnectivityManager::class.java)
        netCallback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) { reconnectNow(); placeSoon(); CallTranslate.networkChanged() }
            override fun onLost(network: Network) { reconnectNow(); placeSoon() }
        }
        try { cm.registerDefaultNetworkCallback(netCallback!!) } catch (_: Exception) {}
        cur = Places.lastPlace(this)
        placeSoon()
        CallTranslate.init(this)
        WakeGuard.init(this)
        Ambient.init(this)
        // after an update or a restart Jarvis starts in the background, where Android refuses the microphone service:
        // "Hey Jarvis" and the listening memory then stayed deaf until the app was opened. Take it right away.
        main.postDelayed({ ensureMic("start") }, 3000)
    }

    // ---------- places: "remind me when I get home / leave work" ----------
    var cur: String? = null                   // the saved place whose Wi-Fi we're on
    private var leaving: String? = null       // left its Wi-Fi; "left" only if it doesn't come back within 2 minutes
    private val placeRun = Runnable { placeCheck() }
    private val leaveRun = Runnable {
        leaving?.let { p -> placeEvent(p, "leave"); if (cur == p) { cur = null; Places.setLastPlace(this, null) } }
        leaving = null
    }

    private fun placeSoon() = main.post { main.removeCallbacks(placeRun); main.postDelayed(placeRun, 4_000) }  // let the network settle

    private fun placeCheck() {
        val name = try { Places.match(this, Places.current(this)) } catch (_: Exception) { null }
        if (name != null && name == cur) { if (leaving == name) { main.removeCallbacks(leaveRun); leaving = null }; return }
        if (name != null) {
            val back = leaving == name
            main.removeCallbacks(leaveRun); leaving = null
            if (cur != null && cur != name) placeEvent(cur!!, "leave")
            cur = name; Places.setLastPlace(this, name)
            if (!back) placeEvent(name, "arrive")
            return
        }
        if (cur != null && leaving == null) { leaving = cur; main.postDelayed(leaveRun, 120_000) }
    }

    private fun placeEvent(place: String, event: String) {
        Log.i("Jarvis", "place $place: $event")
        headless.note("place $place: $event")
        io.execute {
            try {
                val c = open("api/device/place", cookie() ?: "")
                c.requestMethod = "POST"; c.doOutput = true; c.readTimeout = 15_000
                c.setRequestProperty("Content-Type", "application/json")
                c.outputStream.use { it.write(JSONObject().put("place", place).put("event", event).toString().toByteArray()) }
                c.responseCode; c.disconnect()
            } catch (e: Exception) { Log.w("Jarvis", "place event", e) }
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        goForeground()
        updateWake()
        if (loop?.isAlive != true) {
            running = true
            loop = Thread({ listen() }, "jarvis-link").also { it.start() }
        }
        return START_STICKY
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        // some phones stop the service when Jarvis is swiped away from Recents: come straight back
        val pi = PendingIntent.getForegroundService(this, 20, Intent(this, LinkService::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        try { getSystemService(AlarmManager::class.java).set(AlarmManager.ELAPSED_REALTIME_WAKEUP, SystemClock.elapsedRealtime() + 1500, pi) } catch (_: Exception) {}
        super.onTaskRemoved(rootIntent)
    }

    override fun onDestroy() {
        running = false
        instance = null
        connected = false
        detector?.close()
        try { headless.finish() } catch (_: Exception) {}
        main.removeCallbacksAndMessages(null)
        try { netCallback?.let { getSystemService(ConnectivityManager::class.java).unregisterNetworkCallback(it) } } catch (_: Exception) {}
        synchronized(lock) { lock.notifyAll() }
        conn?.disconnect()
        io.shutdown()
        super.onDestroy()
    }

    private fun hasMic() = checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED

    /** Foreground with the microphone type while "Hey Jarvis" is on or call translate needs speech recognition
     *  (and Android allows it right now: Jarvis is in front, see MicActivity). */
    fun goForeground(force: Boolean = false) {
        val wantMic = (Prefs.wake(this) || Ambient.on(this) || force || micOn) && hasMic()
        val n = linkNotification()
        micOn = false
        if (Build.VERSION.SDK_INT >= 34) {
            if (wantMic) try {
                startForeground(ID_LINK, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE)
                micOn = true
                return
            } catch (e: Exception) { Log.w("Jarvis", "microphone type refused (started from the background)", e) }
            startForeground(ID_LINK, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        } else if (Build.VERSION.SDK_INT >= 30 && wantMic) {
            try { startForeground(ID_LINK, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE); micOn = true }
            catch (e: Exception) { startForeground(ID_LINK, n) }
        } else {
            startForeground(ID_LINK, n)
            micOn = wantMic
        }
    }

    // ---------- Host (actions from the background link) ----------
    override fun ensure(perms: Array<String>, cb: (Boolean) -> Unit) {
        val act = MainActivity.current
        if (act != null && MainActivity.visible) act.ensure(perms, cb)
        else cb(perms.all { checkSelfPermission(it) == PackageManager.PERMISSION_GRANTED })
    }

    override fun launch(i: Intent, label: String): Boolean {
        if (MainActivity.visible || WakeActivity.visible || Settings.canDrawOverlays(this)) { startActivity(i); return true }
        val pi = PendingIntent.getActivity(this, 60, i, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        try {
            getSystemService(NotificationManager::class.java).notify(ID_TAP, Notification.Builder(this, CH_TAP)
                .setSmallIcon(R.drawable.ic_notif)
                .setContentTitle("Jarvis")
                .setContentText("Tap to $label")
                .setContentIntent(pi).setAutoCancel(true)
                .build())
        } catch (_: Exception) {}
        return false
    }

    // ---------- notification ----------
    private fun linkNotification(): Notification {
        val open = PendingIntent.getActivity(this, 1, Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val talk = PendingIntent.getActivity(this, 2, MainActivity.listenIntent(this), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val toggle = PendingIntent.getActivity(this, 3,
            Intent(this, MainActivity::class.java).putExtra(MainActivity.EXTRA_TOGGLE_WAKE, true).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val wake = Prefs.wake(this)
        val wakeText = when {
            !wake -> ""
            micOn -> " · Hey Jarvis on"
            else -> " · Hey Jarvis paused, open Jarvis to resume"
        } + if (!Ambient.on(this)) "" else if (Ambient.roomPaused) " · Listening memory: laptop records the room" else if (Ambient.hearsPhone()) " · Listening memory on (room + phone audio)" else " · Listening memory on"
        return Notification.Builder(this, CH_LINK)
            .setSmallIcon(R.drawable.ic_notif)
            .setContentTitle("Jarvis")
            .setContentText(status + wakeText)
            .setOngoing(true)
            .setShowWhen(false)
            .setContentIntent(open)
            .addAction(Notification.Action.Builder(null, "Talk", talk).build())
            .addAction(Notification.Action.Builder(null, if (wake) "Turn off Hey Jarvis" else "Turn on Hey Jarvis", toggle).build())
            .build()
    }

    fun refreshNotification() = setStatus(status)

    /** Mic wanted (Hey Jarvis or listening memory) but the microphone service isn't on: flash the invisible MicActivity. */
    fun ensureMic(why: String) {
        if (micOn || !hasMic() || !(Prefs.wake(this) || Ambient.on(this))) return
        try {
            startActivity(Intent(this, MicActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION))
            main.postDelayed({ updateWake(); refreshNotification() }, 800)
            Log.i("Jarvis", "microphone service requested ($why)")
        } catch (e: Exception) { Log.w("Jarvis", "mic activity", e) }
    }

    private fun setStatus(s: String) {
        status = s
        main.post {
            try { getSystemService(NotificationManager::class.java).notify(ID_LINK, linkNotification()) } catch (_: Exception) {}
        }
    }

    // ---------- "Hey Jarvis" ----------
    private val retryWake = Runnable { updateWake() }

    fun updateWake() {
        // the detector's microphone also feeds the listening memory, so it runs when either is on
        val should = (Prefs.wake(this) || Ambient.on(this)) && micOn && hasMic() && !earBusy && SystemClock.elapsedRealtime() >= holdUntil
        val d = detector ?: WakeWord(this,
            muted = { pageSpeaking() || !Prefs.wake(this) },   // Hey Jarvis off: the mic only feeds listening memory, no wake models (battery)
            onWake = { score, clip -> main.post { confirmWake(score, clip) } },
            onError = { e -> main.post { wakeFailed(e) } },
            strict = { Prefs.wake(this) && WakeGuard.strict() },
            // listening memory only (Hey Jarvis off): keep the detector running for the memory instead of stopping on a wake
            veto = { score, clip, strict -> if (Prefs.wake(this)) WakeGuard.veto(score, clip, strict) else "Hey Jarvis is off" },
        ).also { detector = it }
        if (should) d.start() else d.stop()
    }

    fun wakeStatus(): JSONObject {
        val d = detector
        return JSONObject().put("on", Prefs.wake(this)).put("micType", micOn).put("micPermission", hasMic())
            .put("earBusy", earBusy).put("holdMs", maxOf(0L, holdUntil - SystemClock.elapsedRealtime()))
            .put("listening", d?.active == true).put("peak", d?.takePeak()?.toDouble() ?: 0.0)
            .put("threshold", Prefs.wakeThreshold(this).toDouble())
            .put("level", d?.takeLevel()?.toDouble() ?: 0.0).put("nearMisses", d?.takeNear() ?: 0)
            .put("scored", d?.scored ?: 0L).put("naps", d?.naps ?: 0).put("silentFrames", d?.silentFrames ?: 0L).put("error", d?.lastError ?: "")
            .put("failures", wakeFailures).put("wakes", wakes).put("pageTalking", pageTalking).put("visible", MainActivity.visible)
            .put("overlay", Settings.canDrawOverlays(this)).put("guard", WakeGuard.status())
            .put("handsFree", headless.active).put("log", org.json.JSONArray(synchronized(headless.log) { headless.log.toList() }))
    }

    /** Only Jarvis' own voice is not scored; "Hey Jarvis" keeps working while music plays. */
    private fun pageSpeaking(): Boolean = pageTalking

    private fun wakeFailed(why: String) {
        wakeFailures++
        val delay = minOf(60_000L, 5_000L * wakeFailures)
        Log.w("Jarvis", "wake detector: $why, retrying in ${delay / 1000} s")
        main.removeCallbacks(retryWake)
        main.postDelayed(retryWake, delay)
    }

    /** The floating bubble was tapped: talk now (or stop if a conversation is running). */
    private var bubbleStart: Runnable? = null
    fun talkFromBubble() = main.post {
        // second tap: stop at once and clear the text immediately
        if (headless.active || bubbleStart != null) {
            bubbleStart?.let { main.removeCallbacks(it) }; bubbleStart = null
            if (headless.active) headless.finish()
            earBusy = false; updateWake()
            Bubble.dismissNow()
            return@post
        }
        if (MainActivity.visible) { startActivity(MainActivity.listenIntent(this).addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK)); return@post }
        earBusy = true; updateWake()
        Bubble.showForTalk(this)
        Bubble.update("listening", null, null)
        val r = Runnable { bubbleStart = null; headless.start() }
        bubbleStart = r
        main.postDelayed(r, 250)     // let the wake detector release the microphone
    }

    private val headless by lazy { Headless(this) { main.post { earBusy = false; holdUntil = 0L; updateWake() } } }

    /** The detector can fire on speech or noise that only sounds like it: Whisper must hear "Jarvis" in the last 2.5 s. */
    private val SAID_JARVIS = Regex("(?i)\\b(hey|hi|ok|okay)?\\W*(j|ch|dj|g|tr)(a|e|aa|er|ar)r?(v|b|w)(i|ee|e|a)s\\b|jarvis")

    private fun confirmWake(score: Float, clip: ShortArray) {
        if (!Prefs.wake(this)) return                       // only the listening memory is on, not "Hey Jarvis"
        earBusy = true; updateWake()                      // the detector stays off while we check
        val ck = try { CookieManager.getInstance().getCookie(Device.BASE) ?: "" } catch (_: Exception) { "" }
        // start recording right now (hands-free path): words said while Whisper checks "Jarvis" are kept
        if (!MainActivity.visible) headless.prearm(clip, ck)
        io.execute {
            val heard = headless.checkWake(clip, ck)
            main.post {
                // no answer from the check = no wake (waking anyway is what made Jarvis start by itself)
                if (heard == null || !SAID_JARVIS.containsMatchIn(heard)) {
                    headless.note(if (heard == null) "ignored a wake (%.2f): check got no answer".format(score) else "ignored a false wake (%.2f): '%s'".format(score, heard.take(40)))
                    headless.disarm()
                    // give the early recording ~0.3 s to let go of the microphone before the detector takes it back
                    main.postDelayed({ if (!headless.active) { earBusy = false; updateWake() } }, 300)
                    return@post
                }
                headless.note("wake (%.2f): '%s'".format(score, heard.take(40)))
                earBusy = false
                onWakeWord()
            }
        }
    }

    private fun onWakeWord() {
        wakeFailures = 0
        wakes++
        if (MainActivity.visible) headless.disarm()      // Jarvis came to the front meanwhile: the page takes the mic
        if (!MainActivity.visible) {
            // locked, screen off or Jarvis not in front: the whole exchange happens here, no screen needed
            earBusy = true
            updateWake()
            val pm = getSystemService(android.os.PowerManager::class.java)
            val km = getSystemService(android.app.KeyguardManager::class.java)
            if (!pm.isInteractive || km.isKeyguardLocked) {
                // locked or screen off: light the screen (Jarvis shows over the lock screen, no unlock needed)
                @Suppress("DEPRECATION")
                try { pm.newWakeLock(android.os.PowerManager.SCREEN_BRIGHT_WAKE_LOCK or android.os.PowerManager.ACQUIRE_CAUSES_WAKEUP, "jarvis:screen").acquire(8_000) } catch (_: Exception) {}
            }
            // phone in use: the floating orb with captions; locked or screen off: the Jarvis panel over the lock screen
            val inUse = pm.isInteractive && !km.isKeyguardLocked
            if (!(inUse && Bubble.showForTalk(this))) {
                try { WakeActivity.open(this) } catch (e: Exception) { Log.w("Jarvis", "wake screen", e) }
            }
            headless.start()
            return
        }
        holdUntil = SystemClock.elapsedRealtime() + HOLD_MS     // the mic is the page's for the command
        updateWake()
        main.removeCallbacks(retryWake)
        main.postDelayed(retryWake, HOLD_MS + 100)
        wake("")
    }

    private fun wake(rest: String) {
        val i = Intent(this, MainActivity::class.java).putExtra(MainActivity.EXTRA_WAKE, rest).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (MainActivity.visible || Settings.canDrawOverlays(this)) {
            try { startActivity(i); return } catch (e: Exception) { Log.w("Jarvis", "wake start", e) }
        }
        // no "display over other apps": a full-screen / heads-up notification instead
        val pi = PendingIntent.getActivity(this, 50, i, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        try {
            getSystemService(NotificationManager::class.java).notify(ID_WAKE, Notification.Builder(this, CH_WAKE)
                .setSmallIcon(R.drawable.ic_notif)
                .setContentTitle("Jarvis is listening")
                .setContentText("Tap to talk")
                .setCategory(Notification.CATEGORY_CALL)
                .setFullScreenIntent(pi, true)
                .setContentIntent(pi).setAutoCancel(true).setTimeoutAfter(15_000)
                .build())
        } catch (_: Exception) {}
    }

    // ---------- background link ----------
    fun reconnectNow() {
        conn?.disconnect()
        synchronized(lock) { wakeEarly = true; lock.notifyAll() }
    }

    private fun pause(ms: Long) {
        synchronized(lock) {
            if (!wakeEarly) try { lock.wait(ms) } catch (_: InterruptedException) {}
            wakeEarly = false
        }
    }

    private fun cookie(): String? {
        val l = CountDownLatch(1)
        var v: String? = null
        main.post {
            try { v = CookieManager.getInstance().getCookie(Device.BASE) } catch (e: Exception) { Log.w("Jarvis", "cookie", e) }
            l.countDown()
        }
        l.await(5, TimeUnit.SECONDS)
        return v
    }

    private fun enc(s: String) = URLEncoder.encode(s, "UTF-8")

    private fun open(path: String, cookie: String): HttpURLConnection =
        (URL(Device.BASE + path).openConnection() as HttpURLConnection).apply {
            connectTimeout = 15_000
            setRequestProperty("Cookie", cookie)
            setRequestProperty("User-Agent", Device.userAgent(this@LinkService))
        }

    private fun listen() {
        while (running) {
            try {
                val cookie = cookie()
                if (cookie.isNullOrBlank()) { setStatus("Open Jarvis and sign in to connect"); pause(30_000); continue }
                val q = "id=${enc(Prefs.deviceId(this))}&kind=phone&name=${enc(Device.name(this))}&caps=${enc(Device.LINK_CAPS.joinToString(","))}"
                val c = open("api/device/events?$q", cookie)
                c.readTimeout = 65_000              // the server pings every 20 s
                c.setRequestProperty("Accept", "text/event-stream")
                conn = c
                val code = c.responseCode
                if (code == 401 || code == 403) { setStatus("Open Jarvis and sign in to connect"); c.disconnect(); pause(30_000); continue }
                if (code != 200) throw IOException("HTTP $code")
                connected = true
                setStatus("Connected since ${clock()}")
                BufferedReader(InputStreamReader(c.inputStream, Charsets.UTF_8)).use { r ->
                    var event = ""
                    val data = StringBuilder()
                    while (running) {
                        val line = r.readLine() ?: break
                        when {
                            line.isEmpty() -> {
                                if (event == "action" && data.isNotEmpty()) onAction(data.toString(), cookie)
                                event = ""; data.setLength(0)
                            }
                            line.startsWith(":") -> {}
                            line.startsWith("event:") -> event = line.substring(6).trim()
                            line.startsWith("data:") -> { if (data.isNotEmpty()) data.append('\n'); data.append(line.substring(5).trim()) }
                        }
                    }
                }
            } catch (e: Exception) {
                if (!running) break
                Log.w("Jarvis", "link dropped: ${e.message}")
            } finally {
                connected = false
                conn?.disconnect(); conn = null
            }
            if (!running) break
            setStatus("Offline since ${clock()} · retrying")
            pause(3000)
        }
    }

    private fun clock() = java.text.SimpleDateFormat("HH:mm", java.util.Locale.getDefault()).format(java.util.Date())

    private fun onAction(data: String, cookie: String) {
        val j = try { JSONObject(data) } catch (e: Exception) { return }
        val rid = j.optString("rid")
        val action = j.optString("action")
        val args = j.optJSONObject("args") ?: JSONObject()
        main.post {
            val done: Done = { ok, d, err -> io.execute { postResult(rid, ok, d, err, cookie) } }
            when (action) {
                "info" -> done(true, Device.info(this, Device.LINK_CAPS), null)
                "wake.status" -> main.post { done(true, wakeStatus(), null) }
                "say" -> { headless.announce(args.optString("text")); done(true, null, null) }
                "wake.tune" -> {
                    if (args.has("deviceGuard")) WakeGuard.setDeviceOn(this, args.optBoolean("deviceGuard"))
                    if (args.has("threshold") || !args.has("deviceGuard")) Prefs.setWakeThreshold(this, args.optDouble("threshold", 0.3).toFloat())
                    main.post { done(true, wakeStatus(), null) }
                }
                in Actions.DEVICE -> Actions.run(this, action, args, done)
                else -> done(false, null, "unsupported action: $action")
            }
        }
    }

    private fun postResult(rid: String, ok: Boolean, data: Any?, error: String?, cookie: String) {
        try {
            val body = JSONObject().put("rid", rid).put("ok", ok)
            if (ok) body.put("data", data ?: JSONObject.NULL) else body.put("error", error ?: "failed")
            val c = open("api/device/result", cookie)
            c.readTimeout = 15_000
            c.requestMethod = "POST"
            c.doOutput = true
            c.setRequestProperty("Content-Type", "application/json")
            c.outputStream.use { it.write(body.toString().toByteArray(Charsets.UTF_8)) }
            val code = c.responseCode
            if (code !in 200..299) Log.w("Jarvis", "result for $rid: HTTP $code")
            c.disconnect()
        } catch (e: Exception) {
            Log.w("Jarvis", "could not post result for $rid", e)
        }
    }
}
