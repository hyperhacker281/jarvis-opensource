package org.selfhosted.jarvis

import ai.onnxruntime.OnnxTensor
import ai.onnxruntime.OrtEnvironment
import ai.onnxruntime.OrtSession
import android.annotation.SuppressLint
import android.content.Context
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.os.SystemClock
import android.util.Log
import java.nio.FloatBuffer

/**
 * Low-power "Hey Jarvis" detector: openWakeWord's hey_jarvis model on onnxruntime, fed from AudioRecord
 * (16 kHz mono, 80 ms frames of 1280 samples). Pipeline as in openWakeWord's AudioFeatures/Model:
 *   last 1280 + 480 samples -> melspectrogram.onnx -> 8 frames x 32 (then x/10 + 2)
 *   last 76 mel frames (step 8) -> embedding_model.onnx -> 96 floats
 *   last 16 embeddings -> hey_jarvis_v0.1.onnx -> score 0..1
 * Runs on its own thread while [start]ed; [stop] releases the microphone before it returns.
 * [muted] is polled about twice a second: while it is true the audio is read but not scored.
 */
class WakeWord(
    private val ctx: Context,
    private val muted: () -> Boolean,
    private val onWake: (Float, ShortArray) -> Unit,   // score + the last 2.5 s of audio (for the Whisper check)
    private val onError: (String) -> Unit,
    /** Media plays but the phone's own sound can't be checked: require a higher score (WakeGuard). Polled with [muted]. */
    private val strict: () -> Boolean = { false },
    /** Last check before firing (Jarvis talking, phone audio): null = wake, else the reason it is ignored. May block ~1 s. */
    private val veto: (Float, ShortArray, Boolean) -> String? = { _, _, _ -> null },
) {
    companion object {
        private const val TAG = "JarvisWake"
        private const val RATE = 16_000
        private const val FRAME = 1280               // 80 ms
        private const val CONTEXT = 480              // 3 x 160-sample hops the mel model needs before the frame
        private const val MEL_BINS = 32
        private const val MEL_NEW = 8                // mel frames per 80 ms
        private const val MEL_WIN = 76
        private const val EMB = 96
        private const val EMB_WIN = 16
        private const val REFRACTORY_MS = 2000L
        private const val SILENCE_RMS = 90f            // quiet room ~20-50; speech across the room is well above
        private const val REPLAY = 28                   // frames (2.24 s) re-run after silence; the ring holds 2.5 s
        /** Listening memory (Ambient) gets every 80 ms frame of this microphone, so nothing records twice. */
        @Volatile var tap: ((ShortArray) -> Unit)? = null
    }

    @Volatile private var running = false
    @Volatile private var gen = 0                    // a stopped thread never keeps going after a quick restart
    private var thread: Thread? = null
    @Volatile private var lastWake = 0L

    private var env: OrtEnvironment? = null
    private var mel: OrtSession? = null
    private var emb: OrtSession? = null
    private var kws: OrtSession? = null
    private var melIn = "input"
    private var embIn = "input_1"
    private var kwsIn = "x.1"

    val active get() = running
    /** Diagnostics for wake.status: highest score since the last read, frames scored, last problem. */
    @Volatile var peak = 0f
    @Volatile var scored = 0L
    @Volatile var silentFrames = 0L
    @Volatile var lastError = ""
    fun takePeak(): Float { val p = peak; peak = 0f; return p }
    /** Loudest 80 ms frame (RMS of int16 samples) since the last read: tells whether the mic hears speech at a useful level. */
    @Volatile var level = 0f
    fun takeLevel(): Float { val l = level; level = 0f; return l }
    /** Times the score passed 0.15 but not the threshold since the last read ("almost woke"). */
    @Volatile var nearMisses = 0
    @Volatile var naps = 0                         // times the models paused in a silent room (battery)
    fun takeNear(): Int { val n = nearMisses; nearMisses = 0; return n }

    @Synchronized fun start() {
        if (running) return
        running = true
        val g = ++gen
        thread = Thread({ run(g) }, "jarvis-wake").also { it.priority = Thread.NORM_PRIORITY - 1; it.start() }
    }

    /** Stops listening and waits (briefly) until the microphone is released. */
    @Synchronized fun stop() {
        if (!running) return
        running = false
        gen++
        val t = thread ?: return
        thread = null
        if (t !== Thread.currentThread()) try { t.join(500) } catch (_: InterruptedException) {}
    }

    /** Frees the models (service is going away). */
    @Synchronized fun close() {
        stop()
        synchronized(models) {
            try { mel?.close(); emb?.close(); kws?.close() } catch (_: Exception) {}
            mel = null; emb = null; kws = null
        }
    }

    private val models = Any()

    private fun load(): Boolean {
        synchronized(models) { return loadLocked() }
    }

    private fun loadLocked(): Boolean {
        if (kws != null) return true
        return try {
            val e = OrtEnvironment.getEnvironment()
            fun open(name: String): OrtSession {
                val opts = OrtSession.SessionOptions().apply {
                    setIntraOpNumThreads(1)          // one core, no spinning thread pool
                    setInterOpNumThreads(1)
                    setExecutionMode(OrtSession.SessionOptions.ExecutionMode.SEQUENTIAL)
                    setOptimizationLevel(OrtSession.SessionOptions.OptLevel.ALL_OPT)
                }
                val bytes = ctx.assets.open("wake/$name").use { it.readBytes() }
                return e.createSession(bytes, opts)
            }
            env = e
            mel = open("melspectrogram.onnx").also { melIn = it.inputNames.first() }
            emb = open("embedding_model.onnx").also { embIn = it.inputNames.first() }
            kws = open("hey_jarvis_v0.1.onnx").also { kwsIn = it.inputNames.first() }
            true
        } catch (t: Throwable) {
            Log.e(TAG, "could not load the wake models", t)
            false
        }
    }

    private fun fail(g: Int, why: String) {
        lastError = why
        if (running && gen == g) { running = false; onError(why) }
    }

    @SuppressLint("MissingPermission")   // the service checks RECORD_AUDIO before starting us
    private fun run(g: Int) {
        if (!load()) { fail(g, "models"); return }
        val min = AudioRecord.getMinBufferSize(RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
        val rec = try {
            AudioRecord(MediaRecorder.AudioSource.VOICE_RECOGNITION, RATE, AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT, maxOf(min, FRAME * 2 * 4))
        } catch (t: Throwable) { Log.w(TAG, "AudioRecord", t); null }
        if (rec == null || rec.state != AudioRecord.STATE_INITIALIZED) {
            rec?.release(); fail(g, "microphone"); return
        }
        try {
            rec.startRecording()
            if (rec.recordingState != AudioRecord.RECORDSTATE_RECORDING) { fail(g, "microphone busy"); return }
            loop(rec, g)
        } catch (t: Throwable) {
            Log.w(TAG, "wake loop", t)
            fail(g, t.message ?: "error")
        } finally {
            try { rec.stop() } catch (_: Exception) {}
            rec.release()
        }
    }

    private fun loop(rec: AudioRecord, g: Int) {
        fun live() = running && gen == g
        val e = env!!
        val pcm = ShortArray(FRAME)
        val audio = FloatArray(CONTEXT + FRAME)            // previous 480 samples + this frame
        val melBuf = FloatArray(MEL_WIN * MEL_BINS) { 1f } // openWakeWord starts the mel buffer at ones
        val embBuf = FloatArray(EMB_WIN * EMB)
        var hits = 0                                       // frames in a row over the threshold
        val ring = ShortArray(RATE * 5 / 2)                // the last 2.5 s, so the server can confirm "Jarvis" was said
        var ringPos = 0
        var embCount = 0                                    // real embeddings since (re)start; score only when 16
        var frames = 0
        var isMuted = false
        var isStrict = false
        var quietFrames = 0
        var sleeping = false
        val audioShape = longArrayOf(1, (CONTEXT + FRAME).toLong())
        val melShape = longArrayOf(1, MEL_WIN.toLong(), MEL_BINS.toLong(), 1)
        val embShape = longArrayOf(1, EMB_WIN.toLong(), EMB.toLong())
        val melOut = FloatArray(MEL_NEW * MEL_BINS)

        while (live()) {
            var got = 0
            while (got < FRAME && live()) {
                val n = rec.read(pcm, got, FRAME - got)
                if (n < 0) throw IllegalStateException("read $n")
                got += n
            }
            if (!live()) break

            if (frames++ % 6 == 0) {
                val m = try { muted() } catch (_: Exception) { false }
                if (m != isMuted) { isMuted = m; if (m) embCount = 0 }
                isStrict = try { strict() } catch (_: Exception) { false }
            }

            tap?.let { t -> try { t(pcm.copyOf()) } catch (_: Exception) {} }
            for (v in pcm) { ring[ringPos] = v; ringPos = (ringPos + 1) % ring.size }
            System.arraycopy(audio, FRAME, audio, 0, CONTEXT)
            for (i in 0 until FRAME) audio[CONTEXT + i] = pcm[i].toFloat()
            if (isMuted) continue
            if (pcm.all { it.toInt() == 0 }) silentFrames++
            var sq = 0.0
            for (v in pcm) sq += v.toDouble() * v
            val rms = Math.sqrt(sq / FRAME).toFloat()
            if (rms > level) level = rms   // Android hands a background recorder zeros while another app records

            // 1 + 2: melspectrogram of the last 1760 samples -> 8 new frames, then the embedding of the last 76 mel frames
            fun step(win: FloatArray): Boolean {
                val melCount = OnnxTensor.createTensor(e, FloatBuffer.wrap(win), audioShape).use { t ->
                    mel!!.run(mapOf(melIn to t)).use { r ->
                        val fb = (r[0] as OnnxTensor).floatBuffer
                        val n = minOf(fb.remaining(), melOut.size)
                        fb.get(melOut, 0, n)
                        n
                    }
                }
                if (melCount < melOut.size) return false
                System.arraycopy(melBuf, MEL_NEW * MEL_BINS, melBuf, 0, (MEL_WIN - MEL_NEW) * MEL_BINS)
                for (i in melOut.indices) melBuf[(MEL_WIN - MEL_NEW) * MEL_BINS + i] = melOut[i] / 10f + 2f
                System.arraycopy(embBuf, EMB, embBuf, 0, (EMB_WIN - 1) * EMB)
                OnnxTensor.createTensor(e, FloatBuffer.wrap(melBuf), melShape).use { t ->
                    emb!!.run(mapOf(embIn to t)).use { r ->
                        (r[0] as OnnxTensor).floatBuffer.get(embBuf, (EMB_WIN - 1) * EMB, EMB)
                    }
                }
                return true
            }

            // battery: in a silent room the three models don't run at all. On the first sound again, the last ~2.2 s
            // (kept in the ring) are replayed through the models first, so a "Hey Jarvis" that starts the sound is caught
            if (rms < SILENCE_RMS) quietFrames++ else quietFrames = 0
            if (!sleeping && quietFrames > 25) { sleeping = true; naps++ }
            if (sleeping) {
                if (quietFrames > 0) continue
                sleeping = false
                embCount = 0
                val n = ring.size
                for (j in REPLAY downTo 1) {
                    val end = ringPos - j * FRAME                     // that frame ended here (ring holds the current one too)
                    val win = FloatArray(CONTEXT + FRAME) { k -> ring[Math.floorMod(end - CONTEXT - FRAME + k, n)].toFloat() }
                    if (step(win)) embCount++
                }
            }
            if (!step(audio)) continue
            // the first mel frames are the ones-padding; wait for 16 embeddings of real audio (~1.3 s)
            if (++embCount < EMB_WIN + MEL_WIN / MEL_NEW) continue

            // 3. wake word score
            val score = OnnxTensor.createTensor(e, FloatBuffer.wrap(embBuf), embShape).use { t ->
                kws!!.run(mapOf(kwsIn to t)).use { r -> (r[0] as OnnxTensor).floatBuffer.get(0) }
            }
            scored++
            if (score > peak) peak = score
            val base = Prefs.wakeThreshold(ctx)
            val threshold = if (isStrict) WakeGuard.strictThreshold(base) else base
            if (score >= 0.15f && score < base) nearMisses++
            // "Jarvis" alone is short: one frame over the line is enough, Whisper then checks the words before anything happens
            hits = if (score >= threshold) hits + 1 else 0
            if (hits >= 1) {
                hits = 0
                val now = SystemClock.elapsedRealtime()
                if (now - lastWake < REFRACTORY_MS) continue
                lastWake = now
                val clip = ShortArray(ring.size) { ring[(ringPos + it) % ring.size] }
                // Jarvis' own voice or the phone's own sound (a video saying "Jarvis"): not a person in the room
                val why = try { veto(score, clip, isStrict) } catch (t: Throwable) { Log.w(TAG, "veto", t); null }
                if (why != null) { Log.i(TAG, "wake ignored ($score): $why"); lastWake = SystemClock.elapsedRealtime(); continue }
                if (!live()) break
                Log.i(TAG, "hey jarvis ($score)")
                running = false                     // release the mic for the command recognition
                onWake(score, clip)
                break
            }
        }
    }
}
