package org.selfhosted.jarvis

import android.content.Context
import android.graphics.Bitmap
import android.os.Handler
import android.os.Looper
import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject
import kotlin.concurrent.thread

/**
 * Remote checks of the meeting assistant (POST /api/devices/run):
 *  panel.show {demo}      open it (demo = sample caption, suggestions, Q&A)      panel.hide
 *  panel.status           window, focus log, stealth state, last AI answer
 *  panel.focus {ms}       touch-free test of the typing path (window focus + keyboard)
 *  panel.ask {text, screen, crop:[l,t,r,b]}  ask the AI like the owner would; waits for the answer
 *  panel.stealth {mode}   auto | skip | secure | off
 *  panel.shot             the Read-screen picture exactly as the AI gets it (JPEG)
 *  panel.capturecheck {record, seconds, captions, close}  shows the boxes, takes screencap (+ a11y screenshot)
 *                         with them shown and hidden, compares each box's area (omitted / black / visible) and
 *                         returns the pictures + a short screenrecord MP4 (virtual display = screen sharing path)
 */
object PanelActions {
    val NAMES = listOf("panel.show", "panel.hide", "panel.status", "panel.focus", "panel.ask", "panel.stealth", "panel.shot", "panel.capturecheck")
    private val main = Handler(Looper.getMainLooper())

    fun run(ctx: Context, action: String, a: JSONObject, done: Done) {
        CallTranslate.init(ctx); MeetPanel.init(ctx)
        when (action) {
            "panel.show" -> {
                if (!MeetPanel.show()) { done(false, null, "can't draw over other apps"); return }
                if (a.optBoolean("demo")) MeetPanel.demo()
                main.postDelayed({ done(true, MeetPanel.status(), null) }, 1500)
            }
            "panel.hide" -> { MeetPanel.hide(); done(true, null, null) }
            "panel.status" -> done(true, MeetPanel.status(), null)
            "panel.focus" -> {
                MeetPanel.show()
                main.postDelayed({ MeetPanel.focusTest(a.optLong("ms", 1500)) { done(true, it, null) } }, 1200)
            }
            "panel.stealth" -> { Stealth.setMode(a.optString("mode", "auto")); main.postDelayed({ done(true, Stealth.status(), null) }, 600) }
            "panel.ask" -> {
                MeetPanel.show()
                val before = MeetPanel.lastAsk
                main.postDelayed({
                    val text = a.optString("text")
                    when {
                        a.has("crop") -> {
                            val r = a.optJSONArray("crop")!!
                            Shot.take({ bmp, how ->
                                if (bmp == null) { done(false, null, how); return@take }
                                val c = android.graphics.Rect(r.optInt(0), r.optInt(1), r.optInt(2), r.optInt(3)); c.intersect(0, 0, bmp.width, bmp.height)
                                val part = Bitmap.createBitmap(bmp, c.left, c.top, c.width(), c.height()); bmp.recycle()
                                MeetPanel.ask(text, listOf(Shot.jpeg(part)), "crop"); part.recycle()
                            })
                        }
                        a.optBoolean("screen") -> Shot.take({ bmp, how ->
                            if (bmp == null) { done(false, null, how); return@take }
                            MeetPanel.ask(text, listOf(Shot.jpeg(bmp)), "screen"); bmp.recycle()
                        })
                        else -> MeetPanel.ask(text.ifEmpty { "Say hello in one short sentence." }, emptyList(), "")
                    }
                    thread(isDaemon = true) {
                        val end = System.currentTimeMillis() + 55_000
                        while (System.currentTimeMillis() < end && MeetPanel.lastAsk === before) Thread.sleep(200)
                        done(MeetPanel.lastAsk !== before, MeetPanel.status(), if (MeetPanel.lastAsk === before) "no answer yet" else null)
                    }
                }, 1200)
            }
            "panel.shot" -> Shot.take({ bmp, how ->
                if (bmp == null) { done(false, null, how); return@take }
                val r = JSONObject().put("how", how).put("w", bmp.width).put("h", bmp.height).put("jpeg", b64(small(bmp)))
                bmp.recycle(); done(true, r, null)
            })
            "panel.capturecheck" -> captureCheck(ctx, a, done)
        }
    }

    private fun b64(b: ByteArray) = Base64.encodeToString(b, Base64.NO_WRAP)
    private fun small(b: Bitmap) = Shot.jpeg(b, 900, 62)

    private fun captureCheck(ctx: Context, a: JSONObject, done: Done) {
        if (a.has("stealth")) Stealth.setMode(a.optString("stealth"))
        if (!MeetPanel.show()) { done(false, null, "can't draw over other apps"); return }
        if (!MeetPanel.live) MeetPanel.demo()
        val testCaptions = a.optBoolean("captions", true) && !CallTranslate.status().optBoolean("running")
        if (testCaptions) Bubble.captions(ctx, "TEST · DE → EN", "Can we move the delivery to next Friday?", "Können wir die Lieferung verschieben?", { Bubble.captionsDone() })
        main.postDelayed({
            val rects = Stealth.rects()
            val out = JSONObject().put("stealth", Stealth.status())
            Shot.grab("helper") { shown, how1 ->
                Shot.grab("a11y") { a11yShot, how2 ->
                    Stealth.hideAll(true)
                    main.postDelayed({
                        Shot.grab("helper") { hidden, how3 ->
                            Stealth.hideAll(false)
                            out.put("sources", JSONArray(listOf(how1, how2, how3)))
                            val boxes = JSONArray()
                            for ((name, r) in rects) {
                                val o = JSONObject().put("name", name).put("rect", JSONArray(r.toList()))
                                if (shown != null && hidden != null) compare(shown, hidden, r, o, "screencap")
                                if (a11yShot != null && hidden != null && a11yShot.width == hidden.width) compare(a11yShot, hidden, r, o, "a11y")
                                boxes.put(o)
                            }
                            out.put("boxes", boxes)
                            shown?.let { out.put("screencapShown", b64(small(it))) }
                            hidden?.let { out.put("screencapHidden", b64(small(it))) }
                            a11yShot?.let { out.put("a11yShown", b64(small(it))) }
                            listOf(shown, hidden, a11yShot).forEach { it?.recycle() }
                            thread(isDaemon = true) {
                                if (a.optBoolean("record", true)) try {
                                    val mp4 = ShellHelper.record(a.optInt("seconds", 2).coerceIn(1, 4))
                                    out.put("screenrecordMp4", b64(mp4)).put("screenrecordBytes", mp4.size)
                                } catch (e: Exception) { out.put("screenrecordError", e.message ?: e.javaClass.simpleName) }
                                main.post {
                                    if (testCaptions) Bubble.captionsDone()
                                    if (a.optBoolean("close")) MeetPanel.hide()
                                    done(true, out, null)
                                }
                            }
                        }
                    }, 180)
                }
            }
        }, a.optLong("wait", 1800))
    }

    /** Share of the box's pixels that differ between "shown" and "hidden" (box visible), and that are black. */
    private fun compare(shown: Bitmap, hidden: Bitmap, r: IntArray, o: JSONObject, key: String) {
        val l = r[0].coerceIn(0, shown.width - 1); val t = r[1].coerceIn(0, shown.height - 1)
        val w = minOf(r[2], shown.width - l, hidden.width - l); val h = minOf(r[3], shown.height - t, hidden.height - t)
        if (w <= 0 || h <= 0) { o.put(key, "outside the picture"); return }
        val a = IntArray(w * h); val b = IntArray(w * h)
        shown.getPixels(a, 0, w, l, t, w, h); hidden.getPixels(b, 0, w, l, t, w, h)
        var diff = 0; var black = 0; var n = 0
        for (i in a.indices step 3) {
            n++
            val x = a[i]; val y = b[i]
            val d = maxOf(Math.abs((x shr 16 and 255) - (y shr 16 and 255)), Math.abs((x shr 8 and 255) - (y shr 8 and 255)), Math.abs((x and 255) - (y and 255)))
            if (d > 24) diff++
            if ((x shr 16 and 255) < 10 && (x shr 8 and 255) < 10 && (x and 255) < 10) black++
        }
        val dp = diff * 100.0 / n; val bp = black * 100.0 / n
        o.put(key, JSONObject().put("diffPercent", Math.round(dp * 10) / 10.0).put("blackPercent", Math.round(bp * 10) / 10.0)
            .put("verdict", when { dp < 2 -> "omitted (not in the capture)"; bp > 80 -> "black box"; else -> "VISIBLE" }))
    }
}
