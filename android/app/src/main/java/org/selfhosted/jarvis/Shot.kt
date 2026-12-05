package org.selfhosted.jarvis

import android.graphics.Bitmap
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.view.Display
import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlin.concurrent.thread

/**
 * Screenshot of the phone's screen for the meeting assistant (Read screen / crop), without Jarvis' own boxes:
 * when they carry the skip-screenshot flag (Stealth) they are simply not in the picture; otherwise they are made
 * invisible for ~2 frames while the picture is taken.
 * Source: the accessibility service (fast, when "Jarvis screen reading" is on), else the shell helper's screencap.
 */
object Shot {
    private val main = Handler(Looper.getMainLooper())

    /** cb on the main thread: (bitmap or null, how / why it failed). */
    fun take(cb: (Bitmap?, String) -> Unit, prefer: String = "auto") = main.post {
        val hide = !Stealth.hidesCaptures()
        if (hide) Stealth.hideAll(true)
        main.postDelayed({
            grab(prefer) { bmp, how ->
                if (hide) Stealth.hideAll(false)
                cb(bmp, how + if (hide) " (boxes hidden for the shot)" else " (boxes skipped by the system)")
            }
        }, if (hide) 140L else 0L)
    }

    /** Without hiding anything (for the capture check). cb on the main thread. */
    fun grab(prefer: String, cb: (Bitmap?, String) -> Unit) {
        val sr = ScreenReader.instance
        if (prefer != "helper" && sr != null && Build.VERSION.SDK_INT >= 30) {
            try {
                sr.takeScreenshot(Display.DEFAULT_DISPLAY, sr.mainExecutor, object : android.accessibilityservice.AccessibilityService.TakeScreenshotCallback {
                    override fun onSuccess(r: android.accessibilityservice.AccessibilityService.ScreenshotResult) {
                        var out: Bitmap? = null
                        try {
                            val hw = Bitmap.wrapHardwareBuffer(r.hardwareBuffer, r.colorSpace)
                            out = hw?.copy(Bitmap.Config.ARGB_8888, false); hw?.recycle()
                        } catch (_: Exception) {}
                        try { r.hardwareBuffer.close() } catch (_: Exception) {}
                        if (out != null) cb(out, "accessibility screenshot") else helper(cb, "a11y: empty")
                    }
                    override fun onFailure(code: Int) { helper(cb, "a11y error $code") }
                })
                return
            } catch (e: Exception) { helper(cb, "a11y: ${e.javaClass.simpleName}"); return }
        }
        if (prefer == "a11y") { cb(null, "accessibility service is off"); return }
        helper(cb, "")
    }

    private fun helper(cb: (Bitmap?, String) -> Unit, before: String) {
        thread(name = "shot", isDaemon = true) {
            val r = try { decodeRaw(ShellHelper.shot(false)) to "helper screencap" } catch (e: Exception) { null to "helper: ${e.message ?: e.javaClass.simpleName}" }
            val how = if (before.isEmpty()) r.second else "$before; ${r.second}"
            main.post { cb(r.first, how) }
        }
    }

    /** `screencap` raw output: width, height, format (+ dataspace on newer Android) as little-endian ints, then RGBA. */
    fun decodeRaw(b: ByteArray): Bitmap {
        val bb = ByteBuffer.wrap(b).order(ByteOrder.LITTLE_ENDIAN)
        val w = bb.getInt(0); val h = bb.getInt(4)
        val px = w.toLong() * h * 4
        if (w <= 0 || h <= 0 || px > b.size) throw IllegalStateException("bad screencap ($w x $h, ${b.size} bytes)")
        val header = (b.size - px).toInt()
        val bmp = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
        bmp.copyPixelsFromBuffer(ByteBuffer.wrap(b, header, px.toInt()))
        return bmp
    }

    /** JPEG for the AI: longest side at most `max` px. */
    fun jpeg(src: Bitmap, max: Int = 1600, q: Int = 82): ByteArray {
        val s = minOf(1f, max / maxOf(src.width, src.height).toFloat())
        val b = if (s < 1f) Bitmap.createScaledBitmap(src, (src.width * s).toInt().coerceAtLeast(1), (src.height * s).toInt().coerceAtLeast(1), true) else src
        val out = java.io.ByteArrayOutputStream()
        b.compress(Bitmap.CompressFormat.JPEG, q, out)
        if (b !== src) b.recycle()
        return out.toByteArray()
    }
}
