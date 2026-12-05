package org.selfhosted.jarvis

import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.speech.RecognitionListener
import android.speech.RecognizerIntent
import android.speech.SpeechRecognizer
import android.util.Log
import org.json.JSONObject

/**
 * On-device speech recognition (NATIVE.md section 1). Prefers SpeechRecognizer.createOnDeviceSpeechRecognizer
 * (API 31+), falling back to the normal recognizer with EXTRA_PREFER_OFFLINE. Sends
 * {event:"speech", text, final}, {event:"speech_end"} and {event:"speech_error", error} to [out].
 * In continuous mode it restarts itself after every phrase and every silence until [stop].
 * Must be used on the main thread.
 */
class Ear(private val ctx: Context, private val out: (JSONObject) -> Unit) {
    private val main = Handler(Looper.getMainLooper())
    private var rec: SpeechRecognizer? = null
    private var onDevice = true
    private var continuous = false
    private var lang = "en-IN"
    private var lastPartial = ""
    private var failures = 0
    private var session = 0        // ignores callbacks from a recognizer we already let go
    var active = false
        private set

    fun start(lang: String?, continuous: Boolean) {
        if (active) release()
        this.lang = lang?.takeIf { it.isNotBlank() } ?: "en-IN"
        this.continuous = continuous
        active = true
        failures = 0
        begin()
    }

    /** Stops listening and sends speech_end (unless [quiet]). */
    fun stop(quiet: Boolean = false) {
        if (!active) return
        active = false
        release()
        if (!quiet) out(JSONObject().put("event", "speech_end"))
    }

    private fun release() {
        session++
        main.removeCallbacksAndMessages(null)
        rec?.let { r -> try { r.cancel() } catch (_: Exception) {}; try { r.destroy() } catch (_: Exception) {} }
        rec = null
    }

    private fun create(): SpeechRecognizer? {
        if (onDevice && Build.VERSION.SDK_INT >= 31) {
            try {
                if (SpeechRecognizer.isOnDeviceRecognitionAvailable(ctx)) return SpeechRecognizer.createOnDeviceSpeechRecognizer(ctx)
            } catch (e: Exception) { Log.w("Jarvis", "on-device recognizer", e) }
        }
        onDevice = false
        if (!SpeechRecognizer.isRecognitionAvailable(ctx)) return null
        return SpeechRecognizer.createSpeechRecognizer(ctx)
    }

    private fun intent() = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH).apply {
        putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
        putExtra(RecognizerIntent.EXTRA_LANGUAGE, lang)
        putExtra(RecognizerIntent.EXTRA_PARTIAL_RESULTS, true)
        putExtra(RecognizerIntent.EXTRA_PREFER_OFFLINE, true)
        putExtra(RecognizerIntent.EXTRA_MAX_RESULTS, 1)
        putExtra(RecognizerIntent.EXTRA_CALLING_PACKAGE, ctx.packageName)
    }

    private fun begin() {
        if (!active) return
        val r = rec ?: create()?.also { rec = it; it.setRecognitionListener(listener(session)) }
        if (r == null) { fail("unavailable"); return }
        lastPartial = ""
        try { r.startListening(intent()) } catch (e: Exception) { fail(e.message ?: "start failed") }
    }

    private fun restart(delay: Long) {
        if (!active) return
        main.postDelayed({ begin() }, delay)
    }

    private fun recreate(delay: Long) {
        if (!active) return
        release()
        main.postDelayed({ begin() }, delay)
    }

    private fun fail(error: String) {
        out(JSONObject().put("event", "speech_error").put("error", error))
        stop()
    }

    private fun text(b: Bundle?): String =
        b?.getStringArrayList(SpeechRecognizer.RESULTS_RECOGNITION)?.firstOrNull()?.trim() ?: ""

    private fun listener(s: Int) = object : RecognitionListener {
        override fun onReadyForSpeech(params: Bundle?) {}
        override fun onBeginningOfSpeech() {}
        override fun onRmsChanged(rmsdB: Float) {}
        override fun onBufferReceived(buffer: ByteArray?) {}
        override fun onEndOfSpeech() {}
        override fun onEvent(eventType: Int, params: Bundle?) {}

        override fun onPartialResults(partialResults: Bundle?) {
            if (s != session || !active) return
            val t = text(partialResults)
            if (t.isEmpty() || t == lastPartial) return
            lastPartial = t
            failures = 0
            out(JSONObject().put("event", "speech").put("text", t).put("final", false))
        }

        override fun onResults(results: Bundle?) {
            if (s != session || !active) return
            val t = text(results).ifEmpty { lastPartial }
            if (t.isNotEmpty()) {
                failures = 0
                out(JSONObject().put("event", "speech").put("text", t).put("final", true))
            }
            if (continuous) restart(60) else stop()
        }

        override fun onError(error: Int) {
            if (s != session || !active) return
            when (error) {
                SpeechRecognizer.ERROR_NO_MATCH, SpeechRecognizer.ERROR_SPEECH_TIMEOUT ->
                    if (lastPartial.isNotEmpty()) onResults(null)       // some engines end a phrase this way
                    else if (continuous) restart(60) else stop()
                SpeechRecognizer.ERROR_INSUFFICIENT_PERMISSIONS -> fail("permission")
                SpeechRecognizer.ERROR_RECOGNIZER_BUSY -> recreate(300)
                // 10 too many requests, 11 server disconnected, 12 language not supported, 13 language unavailable
                10, 11, 12, 13 -> {
                    if (onDevice) {
                        if (error == 13 && Build.VERSION.SDK_INT >= 33) try { rec?.triggerModelDownload(intent()) } catch (_: Exception) {}
                        onDevice = false            // use the normal recognizer (still preferring offline)
                        recreate(100)
                    } else other(error)
                }
                else -> other(error)
            }
        }

        private fun other(error: Int) {
            val name = when (error) {
                SpeechRecognizer.ERROR_AUDIO -> "audio"
                SpeechRecognizer.ERROR_CLIENT -> "client"
                SpeechRecognizer.ERROR_NETWORK -> "network"
                SpeechRecognizer.ERROR_NETWORK_TIMEOUT -> "network timeout"
                SpeechRecognizer.ERROR_SERVER -> "server"
                12 -> "language not supported"
                13 -> "language unavailable"
                else -> "error $error"
            }
            failures++
            if (continuous && failures < 6) {
                Log.w("Jarvis", "speech error $name, restarting")
                recreate(400L * failures)
            } else fail(name)
        }
    }
}
