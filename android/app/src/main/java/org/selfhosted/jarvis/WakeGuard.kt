package org.selfhosted.jarvis

import ai.onnxruntime.OnnxTensor
import ai.onnxruntime.OrtEnvironment
import ai.onnxruntime.OrtSession
import android.content.Context
import android.media.AudioManager
import android.os.SystemClock
import android.util.Log
import org.json.JSONArray
import org.json.JSONObject
import java.nio.FloatBuffer

/**
 * Owner's wish (2026-11-18): only a real person in the room wakes Jarvis — not a video, song or game the phone itself
 * plays, and not Jarvis' own voice. Checked by the microphone detector (WakeWord) right before it fires:
 *  1. Jarvis' own voice: no wake while Jarvis talks (page or hands-free) and for 1.5 s after it stops.
 *  2. Phone audio (the helper's PLAY stream, see Ambient): the same "Hey Jarvis" model also runs on what the phone plays.
 *     A microphone wake is ignored when the phone's sound scored a wake within ±1.5 s, or when the phone is playing
 *     speech and the microphone's loudness follows the phone's sound (correlation of the 80 ms level envelopes = the
 *     microphone only hears the loudspeaker, nobody talks over it).
 *  3. No helper: while media plays (AudioManager.isMusicActive) the detector needs a clearly higher score.
 * The PLAY capture excludes Jarvis' own app, so (1) handles Jarvis' voice, never (2).
 */
object WakeGuard {
    private const val TAG = "JarvisWakeGuard"
    private const val TTS_TAIL_MS = 1500L
    private const val WINDOW_MS = 1500L
    private const val FRAME = 1280
    private const val SLOT = 80L

    private lateinit var app: Context
    fun init(ctx: Context) { if (!::app.isInitialized) app = ctx.applicationContext }
    private fun sp() = app.getSharedPreferences("wake_guard", 0)
    /** Use the phone's own sound to reject wakes (keeps the PLAY capture open while Hey Jarvis is on). Default on. */
    fun deviceOn(ctx: Context) = ctx.getSharedPreferences("wake_guard", 0).getBoolean("device", true)
    fun setDeviceOn(ctx: Context, on: Boolean) { init(ctx); sp().edit().putBoolean("device", on).apply() }

    @Volatile var accepted = 0; private set
    @Volatile var ignoredDevice = 0; private set
    @Volatile var ignoredTts = 0; private set
    @Volatile var strictWakes = 0; private set
    private val logs = ArrayDeque<String>()
    private fun log(s: String) {
        Log.i(TAG, s)
        synchronized(logs) {
            logs.addLast(java.text.SimpleDateFormat("HH:mm:ss", java.util.Locale.US).format(java.util.Date()) + " " + s)
            while (logs.size > 30) logs.removeFirst()
        }
    }

    // ---------------- 1. Jarvis' own voice ----------------
    @Volatile private var talking = false
    @Volatile private var talkStart = 0L
    @Volatile private var talkEnd = 0L

    /** LinkService.pageTalking changes (page voice, hands-free replies, announcements). */
    fun talking(on: Boolean) {
        val now = SystemClock.elapsedRealtime()
        if (on && !talking) talkStart = now
        if (!on && talking) talkEnd = now
        talking = on
    }

    /** Jarvis talks now or stopped < 1.5 s ago (a "talking" flag stuck for 3 min is not trusted). */
    fun ttsActive(): Boolean {
        val now = SystemClock.elapsedRealtime()
        return (talking && now - talkStart < 180_000) || now - talkEnd < TTS_TAIL_MS
    }

    // ---------------- 2. the phone's own sound (fed by Ambient's PLAY reader) ----------------
    private class Slot(var at: Long = 0, var rms: Float = 0f, var score: Float = 0f)
    private val slots = Array(128) { Slot() }       // ~10 s of 80 ms frames of phone audio
    private var slotPos = 0
    private val frame = ShortArray(FRAME)
    private var framePos = 0
    @Volatile private var lastDeviceFrame = 0L
    private var scorer: Scorer? = null
    @Volatile var devicePeak = 0f

    /** Phone-audio frames are arriving right now. */
    fun deviceLive() = SystemClock.elapsedRealtime() - lastDeviceFrame < 1000

    /** Raw 16 kHz mono PCM bytes (even count) from the PLAY stream. Runs on Ambient's reader thread. */
    fun deviceFeed(b: ByteArray, n: Int) {
        var i = 0
        while (i + 1 < n) {
            frame[framePos++] = ((b[i].toInt() and 0xff) or (b[i + 1].toInt() shl 8)).toShort()
            i += 2
            if (framePos == FRAME) { framePos = 0; deviceFrame(frame) }
        }
    }

    /** The PLAY stream closed: forget its state. */
    fun deviceClosed() { framePos = 0; scorer?.reset() }

    private fun deviceFrame(pcm: ShortArray) {
        var sq = 0.0
        for (v in pcm) sq += v.toDouble() * v
        val rms = Math.sqrt(sq / pcm.size).toFloat()
        var score = 0f
        if (::app.isInitialized && Prefs.wake(app)) {
            val s = scorer ?: Scorer(app).also { scorer = it }
            score = try { s.feed(pcm, rms) } catch (t: Throwable) { Log.w(TAG, "device scorer", t); 0f }
        }
        if (score > devicePeak) devicePeak = score
        val now = SystemClock.elapsedRealtime()
        synchronized(slots) { slots[slotPos].apply { at = now; this.rms = rms; this.score = score }; slotPos = (slotPos + 1) % slots.size }
        lastDeviceFrame = now
    }

    // ---------------- 3. no helper: media playing ----------------
    /** Polled by the detector: phone audio can't be checked but media plays -> require a higher score. */
    fun strict(): Boolean {
        if (!::app.isInitialized || (deviceOn(app) && deviceLive())) return false
        return try { app.getSystemService(AudioManager::class.java).isMusicActive } catch (_: Exception) { false }
    }
    fun strictThreshold(t: Float) = minOf(0.9f, t + 0.2f)

    // ---------------- the decision ----------------
    /**
     * Called on the detector thread when the microphone scored a wake. Null = a real wake; else why it was ignored.
     * May block up to ~1 s, waiting for the phone audio of the same moment.
     */
    fun veto(score: Float, clip: ShortArray, strict: Boolean): String? {
        if (ttsActive()) { ignoredTts++; log("wake ignored (%.2f): Jarvis talking".format(score)); return "tts" }
        val t = SystemClock.elapsedRealtime()
        if (::app.isInitialized && deviceOn(app) && deviceLive()) {
            // the phone's sound of the same moment can arrive a little after the microphone's: wait for it
            val until = t + 1000
            while (SystemClock.elapsedRealtime() < until && newestSlot() < t + 500) try { Thread.sleep(40) } catch (_: InterruptedException) { break }
            val snap = synchronized(slots) { slots.map { Slot(it.at, it.rms, it.score) } }.filter { it.at > 0 }
            val near = snap.filter { it.at in (t - WINDOW_MS)..(t + WINDOW_MS) }
            val devScore = near.maxOfOrNull { it.score } ?: 0f
            val thr = Prefs.wakeThreshold(app)
            if (devScore >= maxOf(0.25f, thr * 0.6f)) {
                ignoredDevice++; log("wake ignored (%.2f): device audio said it (%.2f)".format(score, devScore)); return "device audio"
            }
            val devLoud = near.filter { it.at <= t + 300 }.maxOfOrNull { it.rms } ?: 0f
            if (devLoud > 400f) {
                val c = echo(clip, snap, t)
                if (c >= 0.8) { ignoredDevice++; log("wake ignored (%.2f): device audio (echo %.2f)".format(score, c)); return "device audio" }
                accepted++; log("wake (%.2f) over phone audio (echo %.2f)".format(score, c)); return null
            }
        }
        if (strict) strictWakes++
        accepted++
        log("wake (%.2f)%s".format(score, if (strict) " (media playing, strict)" else ""))
        return null
    }

    private fun newestSlot(): Long = synchronized(slots) { slots[(slotPos + slots.size - 1) % slots.size].at }

    /**
     * How closely the microphone's loudness (the 2.5 s before the wake) follows the phone's own sound, best over
     * ±640 ms of delay. ~1 = the microphone only hears the loudspeaker.
     */
    private fun echo(clip: ShortArray, dev: List<Slot>, t: Long): Double {
        val n = clip.size / FRAME
        if (n < 10) return 0.0
        val mic = DoubleArray(n) { k ->
            var sq = 0.0
            for (i in k * FRAME until (k + 1) * FRAME) sq += clip[i].toDouble() * clip[i]
            Math.log(Math.sqrt(sq / FRAME) + 30.0)
        }
        val start = t - n * SLOT                 // the clip ends at the wake
        fun devAt(ms: Long): Double {
            var best: Slot? = null; var d = Long.MAX_VALUE
            for (s in dev) { val x = Math.abs(s.at - ms); if (x < d) { d = x; best = s } }
            return Math.log((if (best != null && d <= SLOT) best.rms.toDouble() else 0.0) + 30.0)
        }
        var bestC = 0.0
        for (lag in -8..8) {
            val d = DoubleArray(n) { k -> devAt(start + k * SLOT + SLOT / 2 + lag * SLOT) }
            bestC = maxOf(bestC, corr(mic, d))
        }
        return bestC
    }

    private fun corr(a: DoubleArray, b: DoubleArray): Double {
        val ma = a.average(); val mb = b.average()
        var num = 0.0; var va = 0.0; var vb = 0.0
        for (i in a.indices) { val x = a[i] - ma; val y = b[i] - mb; num += x * y; va += x * x; vb += y * y }
        if (va < 1e-6 || vb < 1e-6) return 0.0
        return num / Math.sqrt(va * vb)
    }

    fun status(): JSONObject = JSONObject()
        .put("deviceGuard", ::app.isInitialized && deviceOn(app)).put("deviceAudio", deviceLive())
        .put("ttsActive", ttsActive()).put("strictNow", strict())
        .put("accepted", accepted).put("ignoredDeviceAudio", ignoredDevice).put("ignoredTts", ignoredTts).put("strictWakes", strictWakes)
        .put("devicePeak", devicePeak.toDouble().also { devicePeak = 0f })
        .put("log", JSONArray(synchronized(logs) { logs.toList() }))

    /**
     * The "Hey Jarvis" pipeline of WakeWord (openWakeWord: mel -> embedding -> hey_jarvis), for the phone's own sound.
     * Own model sessions and buffers; the models skip digital silence and replay the last ~2.2 s when sound returns.
     */
    private class Scorer(ctx: Context) {
        private val env = OrtEnvironment.getEnvironment()
        private fun open(ctx: Context, name: String): OrtSession {
            val opts = OrtSession.SessionOptions().apply {
                setIntraOpNumThreads(1); setInterOpNumThreads(1)
                setExecutionMode(OrtSession.SessionOptions.ExecutionMode.SEQUENTIAL)
                setOptimizationLevel(OrtSession.SessionOptions.OptLevel.ALL_OPT)
            }
            return env.createSession(ctx.assets.open("wake/$name").use { it.readBytes() }, opts)
        }
        private val mel = open(ctx, "melspectrogram.onnx")
        private val emb = open(ctx, "embedding_model.onnx")
        private val kws = open(ctx, "hey_jarvis_v0.1.onnx")
        private val melIn = mel.inputNames.first()
        private val embIn = emb.inputNames.first()
        private val kwsIn = kws.inputNames.first()

        private val audio = FloatArray(480 + FRAME)
        private val melBuf = FloatArray(76 * 32) { 1f }
        private val embBuf = FloatArray(16 * 96)
        private val melOut = FloatArray(8 * 32)
        private val ring = ShortArray(16000 * 5 / 2)
        private var ringPos = 0
        private var embCount = 0
        private var quiet = 0
        private var sleeping = false

        fun reset() { embCount = 0; quiet = 0; sleeping = false; melBuf.fill(1f) }

        private fun step(win: FloatArray): Boolean {
            val n = OnnxTensor.createTensor(env, FloatBuffer.wrap(win), longArrayOf(1, win.size.toLong())).use { t ->
                mel.run(mapOf(melIn to t)).use { r -> val fb = (r[0] as OnnxTensor).floatBuffer; val k = minOf(fb.remaining(), melOut.size); fb.get(melOut, 0, k); k }
            }
            if (n < melOut.size) return false
            System.arraycopy(melBuf, 8 * 32, melBuf, 0, (76 - 8) * 32)
            for (i in melOut.indices) melBuf[(76 - 8) * 32 + i] = melOut[i] / 10f + 2f
            System.arraycopy(embBuf, 96, embBuf, 0, 15 * 96)
            OnnxTensor.createTensor(env, FloatBuffer.wrap(melBuf), longArrayOf(1, 76, 32, 1)).use { t ->
                emb.run(mapOf(embIn to t)).use { r -> (r[0] as OnnxTensor).floatBuffer.get(embBuf, 15 * 96, 96) }
            }
            return true
        }

        /** One 80 ms frame -> wake score (0 while silent or warming up). */
        fun feed(pcm: ShortArray, rms: Float): Float {
            for (v in pcm) { ring[ringPos] = v; ringPos = (ringPos + 1) % ring.size }
            System.arraycopy(audio, FRAME, audio, 0, 480)
            for (i in 0 until FRAME) audio[480 + i] = pcm[i].toFloat()
            if (rms < 30f) quiet++ else quiet = 0          // digital audio: true silence is ~0
            if (!sleeping && quiet > 25) sleeping = true
            if (sleeping) {
                if (quiet > 0) return 0f
                sleeping = false
                embCount = 0
                for (j in 28 downTo 1) {
                    val end = ringPos - j * FRAME
                    val win = FloatArray(480 + FRAME) { k -> ring[Math.floorMod(end - 480 - FRAME + k, ring.size)].toFloat() }
                    if (step(win)) embCount++
                }
            }
            if (!step(audio)) return 0f
            if (++embCount < 16 + 76 / 8) return 0f
            return OnnxTensor.createTensor(env, FloatBuffer.wrap(embBuf), longArrayOf(1, 16, 96)).use { t ->
                kws.run(mapOf(kwsIn to t)).use { r -> (r[0] as OnnxTensor).floatBuffer.get(0) }
            }
        }
    }
}
