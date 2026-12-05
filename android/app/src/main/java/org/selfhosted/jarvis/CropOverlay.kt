package org.selfhosted.jarvis

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.PixelFormat
import android.graphics.Rect
import android.graphics.RectF
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager

/**
 * "✂ Area" of the meeting assistant: a full-screen see-through layer (35 % dim) where the owner drags a rectangle;
 * on release the layer goes away and just that part of the screen is sent to the AI. A tap without dragging, or
 * the ✕ in the corner, cancels. Hidden from captures like the other boxes (Stealth).
 */
object CropOverlay {
    private var view: View? = null
    private var wm: WindowManager? = null

    val showing get() = view != null

    /** done(rect in screen pixels) or done(null) when cancelled. Main thread. */
    @SuppressLint("ClickableViewAccessibility")
    fun start(appCtx: Context, done: (Rect?) -> Unit) {
        if (view != null) return
        val sr = ScreenReader.instance
        val ctx: Context = sr ?: appCtx
        val w = ctx.getSystemService(WindowManager::class.java); wm = w
        val d = ctx.resources.displayMetrics.density
        val v = object : View(ctx) {
            val dim = Paint().apply { color = Color.argb(90, 0, 0, 0) }
            val edge = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE; strokeWidth = 2.5f * d; color = Color.rgb(100, 200, 255) }
            val txt = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.WHITE; textSize = 15 * d; setShadowLayer(4f, 0f, 1f, Color.BLACK) }
            val sel = RectF()
            var has = false
            override fun onDraw(c: Canvas) {
                if (!has) {
                    c.drawRect(0f, 0f, width.toFloat(), height.toFloat(), dim)
                    c.drawText("Drag over the part to send to the AI", 18 * d, height * 0.45f, txt)
                } else {
                    // dim everything except the selection
                    c.drawRect(0f, 0f, width.toFloat(), sel.top, dim)
                    c.drawRect(0f, sel.bottom, width.toFloat(), height.toFloat(), dim)
                    c.drawRect(0f, sel.top, sel.left, sel.bottom, dim)
                    c.drawRect(sel.right, sel.top, width.toFloat(), sel.bottom, dim)
                    c.drawRect(sel, edge)
                }
                c.drawText("✕", width - 40 * d, 70 * d, txt)
            }
        }
        val p = WindowManager.LayoutParams(-1, -1,
            if (sr != null) WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY else WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
            WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN or WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS,
            PixelFormat.TRANSLUCENT).apply {
            gravity = Gravity.TOP or Gravity.START
            if (android.os.Build.VERSION.SDK_INT >= 28) layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
        }
        Stealth.prepare(p)
        var x0 = 0f; var y0 = 0f; var moved = false
        fun finish(r: Rect?) {
            val vv = view ?: return
            view = null
            Stealth.forget(vv)
            try { w.removeViewImmediate(vv) } catch (_: Exception) {}
            // a couple of frames for the layer to leave the screen before the picture is taken
            if (r == null) done(null) else android.os.Handler(android.os.Looper.getMainLooper()).postDelayed({ done(r) }, 80)
        }
        v.setOnTouchListener { _, e ->
            when (e.actionMasked) {
                MotionEvent.ACTION_DOWN -> { x0 = e.rawX; y0 = e.rawY; moved = false }
                MotionEvent.ACTION_MOVE -> {
                    if (Math.abs(e.rawX - x0) + Math.abs(e.rawY - y0) > 12 * d) moved = true
                    if (moved) {
                        val loc = IntArray(2); v.getLocationOnScreen(loc)
                        v.sel.set(minOf(x0, e.rawX) - loc[0], minOf(y0, e.rawY) - loc[1], maxOf(x0, e.rawX) - loc[0], maxOf(y0, e.rawY) - loc[1])
                        v.has = true; v.invalidate()
                    }
                }
                MotionEvent.ACTION_UP -> {
                    val r = Rect(minOf(x0, e.rawX).toInt(), minOf(y0, e.rawY).toInt(), maxOf(x0, e.rawX).toInt(), maxOf(y0, e.rawY).toInt())
                    if (!moved || r.width() < 24 * d || r.height() < 24 * d) finish(null) else finish(r)
                }
                MotionEvent.ACTION_CANCEL -> finish(null)
            }
            true
        }
        try {
            w.addView(v, p)
            view = v
            Stealth.watch("crop", v, w, p)
        } catch (e: Exception) { CallTranslate.log("crop overlay: $e"); done(null) }
    }

    fun cancel() { view?.let { v -> view = null; Stealth.forget(v); try { wm?.removeViewImmediate(v) } catch (_: Exception) {} } }
}
