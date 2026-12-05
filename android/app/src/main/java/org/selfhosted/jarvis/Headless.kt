package org.selfhosted.jarvis

import android.media.AudioAttributes
import android.media.AudioFocusRequest
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioRecord
import android.media.MediaPlayer
import android.media.MediaRecorder
import android.media.ToneGenerator
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.util.Log
import android.webkit.CookieManager
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.Executors
import java.util.concurrent.Future

/**
 * Hands-free Jarvis without the screen: after "Hey Jarvis" while the phone is locked, the screen is off or Jarvis is not
 * in front, the service beeps, listens (on-device recognizer; if that can't run, it records and the server transcribes),
 * asks the brain, speaks the answer, runs device actions and music, and listens again when Jarvis asked something.
 * Main thread only, except the network work on [io] / [tts].
 */
class Headless(private val svc: LinkService, private val onDone: () -> Unit) {
    private val main = Handler(Looper.getMainLooper())
    private val io = Executors.newSingleThreadExecutor()
    private val ttsIo = Executors.newSingleThreadExecutor()
    private val am = svc.getSystemService(AudioManager::class.java)
    private val attrs = AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_ASSISTANT)
        .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH).build()
    private var focus: AudioFocusRequest? = null
    private var wl: PowerManager.WakeLock? = null
    private var ear: Ear? = null
    private var player: MediaPlayer? = null
    private var tone: ToneGenerator? = null
    private var cookie = ""
    private var turns = 0
    private var gen = 0
    var active = false
        private set
    /** Recording started the moment the detector fired, before Whisper confirmed "Jarvis" (nothing said in between is lost). */
    private var armed = false
    private var preDone = false
    private var preWav: ByteArray? = null
    /** Background loudness (RMS) measured from the audio before "Hey Jarvis"; speech has to stand out from it. */
    @Volatile private var noiseFloor = 0.0
    @Volatile private var ownerLevel = 0.0      // how loud the owner spoke in this conversation (reset by finish)
    @Volatile private var beepAt = 0L
    /** Last steps, read remotely through wake.status (no adb needed). */
    val log = java.util.ArrayDeque<String>()
    fun note(m: String) {
        Log.i("Jarvis", "headless: $m")
        synchronized(log) { log.addLast(java.text.SimpleDateFormat("HH:mm:ss", java.util.Locale.US).format(java.util.Date()) + " " + m); while (log.size > 30) log.removeFirst() }
    }

    /** The detector fired: start recording now, while the server checks the word. [clip] = the 2.5 s before the wake. */
    fun prearm(clip: ShortArray, ck: String) {
        if (active || armed) return
        cookie = ck
        noiseFloor = quietLevel(clip)
        armed = true; preDone = false; preWav = null; turns = 1; gen++
        val g = gen
        io.execute {
            val wav = recordWav(60)
            main.post {
                if (g != gen) return@post
                preWav = wav; preDone = true
                if (active) afterRecord(wav, true, g)
            }
        }
    }

    /** Not "Jarvis" after all: drop what was recorded. */
    fun disarm() {
        if (!armed || active) return
        armed = false; gen++
    }

    fun start() {
        if (active) { note("wake ignored: already active"); return }
        val pre = armed
        active = true; armed = false
        if (!pre) { turns = 0; gen++ }
        note("wake")
        beep()                  // first: the "I heard you" sound, the recording is already running
        cookie = try { CookieManager.getInstance().getCookie(Device.BASE) ?: "" } catch (_: Exception) { "" }
        wl = svc.getSystemService(PowerManager::class.java).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "jarvis:talk").apply { acquire(180_000) }
        focus = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN_TRANSIENT_MAY_DUCK).setAudioAttributes(attrs).build()
        try { am.requestAudioFocus(focus!!) } catch (_: Exception) {}
        fetchFillers()
        if (!pre) { listen(first = true); return }
        WakeActivity.show("listening", "", "")
        if (preDone) afterRecord(preWav, true, gen)     // already finished speaking while the word was checked
    }

    /** RMS of the quieter 100 ms pieces of [clip] (20th percentile): the room's noise, not the speech. */
    private fun quietLevel(clip: ShortArray): Double {
        val rms = (0 until clip.size / 1600).map { f ->
            var sq = 0.0
            for (i in f * 1600 until (f + 1) * 1600) sq += clip[i].toDouble() * clip[i]
            Math.sqrt(sq / 1600)
        }.filter { it > 1.0 }.sorted()                  // all-zero pieces = mic not started yet
        return if (rms.isEmpty()) 0.0 else rms[rms.size / 5]
    }

    /** A reminder spoken out loud when nobody is talking to Jarvis (not during a call or a conversation). */
    fun announce(text: String) {
        if (active || text.isBlank() || am.mode != AudioManager.MODE_NORMAL) return
        cookie = try { CookieManager.getInstance().getCookie(Device.BASE) ?: "" } catch (_: Exception) { "" }
        val fr = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN_TRANSIENT_MAY_DUCK).setAudioAttributes(attrs).build()
        ttsIo.execute {
            val f = tts(text, 200) ?: return@execute
            main.post {
                if (active) { f.delete(); return@post }
                try { am.requestAudioFocus(fr) } catch (_: Exception) {}
                playFile(f) { try { am.abandonAudioFocusRequest(fr) } catch (_: Exception) {} }
            }
        }
    }

    fun finish() {
        if (!active) return
        note("done")
        WakeActivity.show("done")
        active = false; armed = false; noiseFloor = 0.0; ownerLevel = 0.0; gen++
        main.removeCallbacks(fillerRun); afterFiller = null; fillerPlaying = false
        ear?.stop(quiet = true); ear = null
        player?.let { try { it.release() } catch (_: Exception) {} }; player = null
        tone?.release(); tone = null
        focus?.let { try { am.abandonAudioFocusRequest(it) } catch (_: Exception) {} }
        LinkService.pageTalking = false
        wl?.let { if (it.isHeld) it.release() }; wl = null
        onDone()
    }

    private fun beep() {
        try {
            if (tone == null) tone = ToneGenerator(AudioManager.STREAM_MUSIC, 80)
            beepAt = android.os.SystemClock.elapsedRealtime()
            tone?.startTone(ToneGenerator.TONE_PROP_ACK, 160)
        } catch (_: Exception) {}
    }

    // ---------- 1. listen: record until a pause, the server transcribes (Whisper, with his song names as hints) ----------
    private fun listen(first: Boolean = false) {
        if (!active) return
        WakeActivity.show("listening", "", "")
        turns++
        val g = gen
        io.execute {
            val wav = recordWav(if (first) 80 else 80)
            main.post { if (g == gen) afterRecord(wav, first, g) }
        }
    }

    private fun afterRecord(wav: ByteArray?, first: Boolean, g: Int) {
        note(if (wav == null) "heard nothing" else "heard ${wav.size / 32000.0}s, transcribing")
        if (wav != null) WakeActivity.show("thinking")      // no "One moment, sir." filler (owner wants the answer only)
        io.execute {
            val r = if (wav == null) null else postAudio(wav)
            main.post {
                main.removeCallbacks(fillerRun)
                if (g != gen) return@post
                if (fillerPlaying) { afterFiller = { if (g == gen) answer(wav, first, r) }; return@post }
                answer(wav, first, r)
            }
        }
    }

    // ---------- "One moment, sir." while a slow answer (AI, web search) is on its way ----------
    private val FILLER_MS = 3_500L
    private var fillerPlaying = false
    private var afterFiller: (() -> Unit)? = null
    private val fillers = listOf("One moment, sir.", "On it, sir.", "Just a moment, sir.")
    private val fillerRun = Runnable {
        if (!active || fillerPlaying) return@Runnable
        val f = java.io.File(svc.cacheDir, "filler-${(0 until fillers.size).random()}.mp3")
        if (!f.exists()) return@Runnable          // not fetched yet (fetchFillers at the start of each wake)
        fillerPlaying = true
        playFile(f, keep = true) { fillerPlaying = false; afterFiller?.let { afterFiller = null; it() } }
    }

    private fun fetchFillers() {
        fillers.forEachIndexed { i, t ->
            val f = java.io.File(svc.cacheDir, "filler-$i.mp3")
            if (!f.exists() || f.length() < 1000) ttsIo.execute { tts(t, 100 + i)?.let { it.renameTo(f) } }
        }
    }

    private fun answer(wav: ByteArray?, first: Boolean, r: JSONObject?) {
        run {
            run {
                when {
                    // woke but nothing said: close quietly (the owner found "Yes, sir?" after false wakes annoying, 2026-11-17)
                    wav == null -> { WakeActivity.show("listening", "Didn't hear anything", ""); finish() }
                    r == null -> say("Sorry sir, I can't reach the server.") { finish() }
                    // only noise / background without words: stop instead of listening again and again
                    r.optString("heard").isBlank() && r.optString("say").isBlank() -> { note("no words"); finish() }
                    else -> { note("'${r.optString("heard")}' -> ${r.optString("say").take(60)}"); handle(r) }
                }
            }
        }
    }

    @Suppress("MissingPermission")
    /** Records until 1.4 s of quiet after speech; null when nothing is said within [waitFrames] x 100 ms. */
    private fun recordWav(waitFrames: Int): ByteArray? {
        val rate = 16_000
        val min = AudioRecord.getMinBufferSize(rate, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
        var rec: AudioRecord? = null
        for (attempt in 0 until 8) {             // the wake detector may still be letting go of the microphone
            rec = try { AudioRecord(MediaRecorder.AudioSource.VOICE_RECOGNITION, rate, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, maxOf(min, 6400)) } catch (_: Exception) { null }
            if (rec != null && rec.state == AudioRecord.STATE_INITIALIZED) break
            rec?.release(); rec = null
            Thread.sleep(120)
        }
        if (rec == null) { note("microphone unavailable"); return null }
        val out = ByteArrayOutputStream()
        val buf = ShortArray(1600)                      // 100 ms
        // background noise: from before the wake word when known, else the quietest of the first 600 ms (minus the beep)
        var noise = noiseFloor; val early = mutableListOf<Double>()
        var spoke = false; var quiet = 0; var t = 0; var speechSum = 0.0; var speechN = 0; var spokeAt = 0
        try {
            rec.startRecording()
            while (t < 120 && (active || armed)) {      // at most 12 s
                var got = 0
                while (got < buf.size) { val r = rec.read(buf, got, buf.size - got); if (r <= 0) break; got += r }
                t++
                var sq = 0.0
                for (v in buf) sq += v.toDouble() * v
                val rms = Math.sqrt(sq / buf.size)
                val beeping = android.os.SystemClock.elapsedRealtime() - beepAt < 350
                if (noiseFloor <= 0.0 && t <= 6 && !beeping) { early.add(rms); noise = early.minOrNull() ?: 0.0 }
                // speech must stand well above the room (TV, music, fan); it has ended when the level falls back
                // near the room or far below how loud the person spoke
                // the owner talks close to the phone, so his voice is much louder than a TV or people in the room:
                // after the first turn, speech must also reach half of how loud he was; and he has stopped when the
                // level falls well below his own (background talk that never stops no longer keeps the recording open)
                val base = if (turns <= 1) maxOf(380.0, noise * 2.0) else maxOf(450.0, noise * 2.5)
                val start = if (ownerLevel > 0 && turns > 1) maxOf(base, ownerLevel * 0.45) else base
                val avg = if (speechN > 0) speechSum / speechN else start
                val stillTalking = maxOf(350.0, noise * 1.6, avg * 0.5)
                val loud = !beeping && rms > (if (spoke) stillTalking else start)
                if (loud && t > 1) {
                    if (!spoke) spokeAt = t
                    spoke = true; quiet = 0; speechSum += rms; speechN++
                } else if (spoke) quiet++
                val bb = ByteBuffer.allocate(buf.size * 2).order(ByteOrder.LITTLE_ENDIAN)
                for (v in buf) bb.putShort(v)
                out.write(bb.array())
                if (spoke && t % 12 == 0 && partBusy.compareAndSet(false, true)) {
                    val sofar = out.toByteArray(); val g = gen
                    partIo.execute {
                        try { transcribe(wavOf(sofar))?.trim()?.takeIf { it.isNotEmpty() }?.let { txt -> main.post { if (g == gen && active) WakeActivity.partial(txt) } } }
                        finally { partBusy.set(false) }
                    }
                }
                if (spoke && quiet >= 12) break          // 1.2 s of quiet after speech (short pauses mid-sentence don't cut you off)
                if (spoke && t - spokeAt >= 100) break   // 10 s of speech: a command never needs more (noise that never stops)
                if (!spoke && t >= waitFrames) break
            }
        } finally { try { rec.stop() } catch (_: Exception) {}; rec.release() }
        if (!spoke) return null
        if (speechN > 0) { val a = speechSum / speechN; ownerLevel = if (ownerLevel <= 0) a else ownerLevel * 0.5 + a * 0.5 }
        return wavOf(out.toByteArray(), rate)
    }

    // ---------- 2. think ----------
    private fun client() = JSONObject().put("kind", "phone").put("app", "android").put("headless", true)
        .put("caps", JSONArray(Device.LINK_CAPS))

    private fun ask(text: String) {
        val g = gen
        io.execute {
            val r = postJson("api/ask", JSONObject().put("text", text).put("client", client()))
            main.post { if (g == gen) handle(r) }
        }
    }

    private fun handle(r: JSONObject?) {
        if (!active) return
        if (r == null) { say("Sorry sir, I can't reach the server.") { finish() }; return }
        r.optJSONObject("player")?.let { music(it) }
        val say = r.optString("say")
        serverParts = r.optJSONArray("chunks")?.let { a -> (0 until a.length()).map { a.optString(it) }.filter { it.isNotBlank() } }
        WakeActivity.show("speaking", r.optString("heard").ifBlank { null }, say)
        val n = r.optJSONObject("native")
        if (n != null) {
            val g = gen
            say(say) {
                Actions.run(svc, n.optString("action"), n.optJSONObject("args") ?: JSONObject()) { ok, data, err ->
                    io.execute {
                        val body = JSONObject().put("rid", n.opt("rid")).put("ok", ok).put("data", data ?: JSONObject.NULL).put("error", err ?: JSONObject.NULL)
                        val next = postJson("api/native/done", body)
                        main.post { if (g == gen) handle(next) }
                    }
                }
            }
            return
        }
        // a conversation: listen again after every answer (not when music just started), quietly ending after ~8 s of silence
        val music = r.optJSONObject("player")?.optString("cmd") == "play"
        // listen again only when Jarvis asked something (a question or a yes/no); otherwise the conversation ends
        val asks = r.optBoolean("expect") || say.trim().endsWith("?")
        say(say) { if (!music && asks && turns < 20 && active) { beep(); listen() } else finish() }
    }

    private fun music(p: JSONObject) {
        val cmd = p.optString("cmd")
        if (cmd == "play") {
            val songs = p.optJSONArray("songs") ?: return
            Actions.run(svc, "music.play", JSONObject().put("songs", songs).put("i", p.optInt("i", 0))) { _, _, _ -> }
        } else {
            val key = when (cmd) { "pause" -> "pause"; "resume" -> "play"; "next" -> "next"; "prev" -> "prev"; "toggle" -> "toggle"; else -> return }
            Actions.run(svc, "media", JSONObject().put("key", key)) { _, _, _ -> }
        }
    }

    // ---------- 3. speak (in short pieces: the first plays while the next is made) ----------
    private fun chunks(text: String): List<String> {
        val out = mutableListOf<String>()
        for (raw in Regex("[^.!?;]+[.!?;]*").findAll(text).map { it.value.trim() }.filter { it.isNotEmpty() }) {
            var s = raw
            if (out.isEmpty() && s.length > 70) {
                val i = s.indexOf(", ", 18)
                if (i in 1 until 70) { out.add(s.substring(0, i + 1)); s = s.substring(i + 2) }
            }
            if (out.isNotEmpty() && out.last().length + s.length < 60) out[out.size - 1] = out.last() + " " + s else out.add(s)
        }
        return out
    }

    /** The brain's split of the reply (its first pieces are already voiced on the server). */
    private var serverParts: List<String>? = null

    private fun say(text: String, then: () -> Unit) {
        val sp = serverParts; serverParts = null
        val parts = if (sp != null && sp.joinToString(" ").replace(" ", "") == text.replace(" ", "")) sp else chunks(text)
        if (parts.isEmpty() || !active) { then(); return }
        val g = gen
        fun play(i: Int, f: Future<File?>) {
            val next = if (i + 1 < parts.size) ttsIo.submit<File?> { tts(parts[i + 1], i + 1) } else null
            io.execute {
                val file = try { f.get() } catch (_: Exception) { null }
                main.post {
                    if (g != gen) return@post
                    if (file == null) { then(); return@post }
                    playFile(file) { if (next != null && g == gen) play(i + 1, next) else if (g == gen) then() }
                }
            }
        }
        play(0, ttsIo.submit<File?> { tts(parts[0], 0) })
    }

    private fun playFile(f: File, keep: Boolean = false, then: () -> Unit) {
        val mp = MediaPlayer()
        player = mp
        LinkService.pageTalking = true
        var ended = false
        fun end() { if (ended) return; ended = true; try { mp.release() } catch (_: Exception) {}; if (player === mp) player = null; LinkService.pageTalking = false; if (!keep) f.delete(); then() }
        try {
            mp.setAudioAttributes(attrs)
            mp.setDataSource(f.path)
            mp.setOnCompletionListener { end() }
            mp.setOnErrorListener { _, _, _ -> end(); true }
            mp.setOnPreparedListener { it.start() }
            mp.prepareAsync()
        } catch (e: Exception) { Log.w("Jarvis", "play", e); end() }
    }

    private fun tts(text: String, i: Int): File? {
        val c = conn("api/speak") ?: return null
        return try {
            c.setRequestProperty("Content-Type", "application/json")
            c.outputStream.use { it.write(JSONObject().put("text", text).put("voice", "george").put("speed", 1.02).toString().toByteArray()) }
            if (c.responseCode !in 200..299) return null
            File(svc.cacheDir, "say-$gen-$i.mp3").apply { writeBytes(c.inputStream.readBytes()) }
        } catch (e: Exception) { Log.w("Jarvis", "tts", e); null } finally { c.disconnect() }
    }

    // ---------- http ----------
    private fun conn(path: String): HttpURLConnection? = try {
        (URL(Device.BASE + path).openConnection() as HttpURLConnection).apply {
            connectTimeout = 10_000; readTimeout = 60_000; requestMethod = "POST"; doOutput = true
            setRequestProperty("Cookie", cookie)
            setRequestProperty("User-Agent", Device.userAgent(svc))
        }
    } catch (_: Exception) { null }

    private fun postJson(path: String, body: JSONObject): JSONObject? {
        val c = conn(path) ?: return null
        return try {
            c.setRequestProperty("Content-Type", "application/json")
            c.outputStream.use { it.write(body.toString().toByteArray(Charsets.UTF_8)) }
            if (c.responseCode in 200..299) JSONObject(c.inputStream.bufferedReader().readText()) else null
        } catch (e: Exception) { Log.w("Jarvis", "post $path", e); null } finally { c.disconnect() }
    }

    private val partIo = Executors.newSingleThreadExecutor()
    private val partBusy = java.util.concurrent.atomic.AtomicBoolean(false)

    /** 16 kHz mono 16-bit PCM bytes -> WAV file bytes. */
    private fun wavOf(pcm: ByteArray, rate: Int = 16_000): ByteArray {
        val h = ByteBuffer.allocate(44).order(ByteOrder.LITTLE_ENDIAN)
        h.put("RIFF".toByteArray()).putInt(36 + pcm.size).put("WAVE".toByteArray()).put("fmt ".toByteArray()).putInt(16)
            .putShort(1).putShort(1).putInt(rate).putInt(rate * 2).putShort(2).putShort(16).put("data".toByteArray()).putInt(pcm.size)
        return h.array() + pcm
    }

    /** Whisper only (no thinking): the words in this audio, or null when the server can't be reached. */
    private fun transcribe(wav: ByteArray, mode: String = "live"): String? = postAudio(wav, mode)?.optString("text")

    /** The wake detector fired: did the person really say "Jarvis"? Text Whisper heard, null = could not check. */
    fun checkWake(clip: ShortArray, ck: String): String? {
        cookie = ck
        val b = ByteBuffer.allocate(clip.size * 2).order(ByteOrder.LITTLE_ENDIAN)
        for (v in clip) b.putShort(v)
        return transcribe(wavOf(b.array()), "wake")
    }

    private fun postAudio(wav: ByteArray, mode: String = "main"): JSONObject? {
        val c = conn("api/listen") ?: return null
        if (mode != "main") c.readTimeout = 6_000
        val b = "----jarvis${System.nanoTime()}"
        return try {
            c.setRequestProperty("Content-Type", "multipart/form-data; boundary=$b")
            c.outputStream.use { o ->
                fun field(name: String, v: String) = o.write("--$b\r\nContent-Disposition: form-data; name=\"$name\"\r\n\r\n$v\r\n".toByteArray())
                field("client", client().toString())
                if (mode != "main") field("mode", mode)
                o.write("--$b\r\nContent-Disposition: form-data; name=\"audio\"; filename=\"a.wav\"\r\nContent-Type: audio/wav\r\n\r\n".toByteArray())
                o.write(wav)
                o.write("\r\n--$b--\r\n".toByteArray())
            }
            if (c.responseCode in 200..299) JSONObject(c.inputStream.bufferedReader().readText()) else null
        } catch (e: Exception) { Log.w("Jarvis", "listen upload", e); null } finally { c.disconnect() }
    }
}
