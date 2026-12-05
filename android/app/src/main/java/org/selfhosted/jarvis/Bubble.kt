package org.selfhosted.jarvis

import android.animation.ValueAnimator
import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.PixelFormat
import android.graphics.RadialGradient
import android.graphics.RectF
import android.graphics.Shader
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.InsetDrawable
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.text.TextUtils
import android.util.TypedValue
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.view.animation.LinearInterpolator
import android.view.animation.OvershootInterpolator
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast

/**
 * Floating Jarvis orb (owner's design, 2026-11-17).
 *  - idle: the Jarvis icon; it tucks into the nearest screen edge 5 s after Jarvis stops listening / talking,
 *    leaving a thin see-through handle (tap or slide it inwards to bring Jarvis back)
 *  - listening / thinking / speaking: the reactor animation from the Jarvis app
 *  - tap: talk; tap again: stop at once (text disappears immediately); drag to move; long-press: menu (resume for this job, hide)
 *  - text, "Translate this call?" (Yes / No) and call captions appear on the free side of the orb:
 *    orb on the right -> to its left, on the left -> to its right, in the middle -> below (above near the bottom)
 * Drawn as an accessibility overlay when Jarvis' screen-reading service is on (Samsung's call screen hides
 * normal app overlays).
 */
object Bubble {
    private val main = Handler(Looper.getMainLooper())
    private var wm: WindowManager? = null
    private var root: LinearLayout? = null
    private var params: WindowManager.LayoutParams? = null
    private var orb: Orb? = null
    private var slot: LinearLayout? = null
    private var card: LinearLayout? = null
    private var label: TextView? = null
    private var caption: TextView? = null
    private var buttons: LinearLayout? = null
    private var side: LinearLayout? = null
    private var sideHead: TextView? = null
    private var sideBody: TextView? = null
    private var sideDe: TextView? = null
    private var tab: View? = null
    private var captionScroll: Scroll? = null
    private var sideScroll: Scroll? = null
    private var appRef: Context? = null
    private var state = "idle"
    private var temp = false          // shown only for this conversation / call (not pinned)
    private var asking = false
    private var sideOn = false
    private var a11y = false
    private var docked: String? = null   // "left" / "right" while tucked into an edge
    private var mode = ""                // R, L, MT, MB: where the text goes
    private var size = 0; private var pad = 0; private var sw = 0; private var sh = 0
    private var ox = 0; private var oy = 0  // orb's top-left on screen
    private val hideCard = Runnable { fadeCard() }
    private val hideTemp = Runnable { if (temp && !busy()) remove() }
    private val autoDock = Runnable { if (!busy() && root != null && docked == null) { docked = if (ox + size / 2 < sw / 2) "left" else "right"; layout() } }

    fun wanted(ctx: Context) = ctx.getSharedPreferences("bubble", 0).getBoolean("on", true)
    private fun want(ctx: Context, on: Boolean) = ctx.getSharedPreferences("bubble", 0).edit().putBoolean("on", on).apply()
    val showing get() = root != null
    private fun dp(ctx: Context, v: Float) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, ctx.resources.displayMetrics)
    fun canDraw(ctx: Context) = ScreenReader.instance != null || Settings.canDrawOverlays(ctx)
    private fun busy() = state != "idle" || asking || sideOn

    fun show(c: Context): Boolean {
        val ctx = c.applicationContext
        if (!canDraw(ctx)) return false
        want(ctx, true)
        main.post { temp = false; main.removeCallbacks(hideTemp); if (root == null) attach(ctx) }
        return true
    }

    fun showForTalk(c: Context): Boolean {
        val ctx = c.applicationContext
        if (!canDraw(ctx)) return false
        main.post { main.removeCallbacks(hideTemp); if (root == null) { temp = true; attach(ctx) } }
        return true
    }

    /** The accessibility service just connected: redraw as an accessibility overlay (stays over the call screen). */
    fun refresh(c: Context) {
        val ctx = c.applicationContext
        main.post {
            if (root != null && !a11y) detach()
            if (root == null && wanted(ctx)) { temp = false; attach(ctx) }
        }
    }

    fun hide(c: Context) { want(c.applicationContext, false); main.post { if (!busy()) remove() else temp = true } }

    private fun clearRefs() {
        root = null; orb = null; slot = null; card = null; caption = null; label = null; buttons = null
        side = null; sideHead = null; sideBody = null; sideDe = null; tab = null; mode = ""; sideChatBtn = null
    }

    private fun detach() {
        orb?.stop()
        root?.let { Stealth.forget(it); try { wm?.removeView(it) } catch (_: Exception) {} }
        clearRefs()
    }

    private fun remove() {
        val r = root ?: return
        orb?.stop()
        main.removeCallbacks(autoDock)
        Stealth.forget(r)
        r.animate().alpha(0f).setDuration(200).withEndAction { try { wm?.removeView(r) } catch (_: Exception) {} }.start()
        clearRefs()
        temp = false; asking = false; sideOn = false
        removeSuggest()
    }

    private fun panel(ctx: Context) = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM,
        intArrayOf(Color.argb(240, 22, 30, 52), Color.argb(240, 10, 14, 28))).apply {
        cornerRadius = dp(ctx, 20f); setStroke(dp(ctx, 1f).toInt(), Color.argb(90, 120, 200, 255))
    }

    @SuppressLint("ClickableViewAccessibility")
    private fun attach(appCtx: Context) {
        val sr = ScreenReader.instance
        a11y = sr != null
        val ctx: Context = sr ?: appCtx
        appRef = appCtx
        val w = ctx.getSystemService(WindowManager::class.java); wm = w
        val b = try { w.currentWindowMetrics.bounds } catch (_: Exception) { null }
        sw = b?.width() ?: ctx.resources.displayMetrics.widthPixels
        sh = b?.height() ?: ctx.resources.displayMetrics.heightPixels
        size = dp(ctx, 64f).toInt(); pad = dp(ctx, 6f).toInt()
        val sp = appCtx.getSharedPreferences("bubble", 0)
        ox = sp.getInt("ox", sw - size - dp(ctx, 16f).toInt()).coerceIn(0, sw - size)
        oy = sp.getInt("oy", sh / 4).coerceIn(0, sh - size)
        docked = sp.getString("dock", null)
        val o = Orb(ctx); orb = o

        // text / question card
        val lab = TextView(ctx).apply { textSize = 11f; letterSpacing = 0.12f; typeface = Typeface.DEFAULT_BOLD; setTextColor(Color.rgb(110, 215, 255)); isAllCaps = true }
        val cap = TextView(ctx).apply {
            setTextColor(Color.argb(240, 255, 255, 255)); textSize = 15f
            setLineSpacing(0f, 1.15f); maxWidth = dp(ctx, 250f).toInt()
        }
        val capScroll = Scroll(ctx, dp(ctx, 220f).toInt()).apply { addView(cap) }
        val btns = LinearLayout(ctx).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.END; visibility = View.GONE }
        val cd = LinearLayout(ctx).apply {
            orientation = LinearLayout.VERTICAL
            val ph = dp(ctx, 16f).toInt(); val pv = dp(ctx, 11f).toInt(); setPadding(ph, pv, ph, pv)
            background = panel(ctx); elevation = dp(ctx, 8f)
            addView(lab); addView(capScroll, LinearLayout.LayoutParams(-2, -2).apply { topMargin = dp(ctx, 3f).toInt() })
            addView(btns, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(ctx, 10f).toInt() })
            visibility = View.GONE
        }
        card = cd; caption = cap; label = lab; buttons = btns; captionScroll = capScroll

        // call captions
        val sHead = TextView(ctx).apply { textSize = 10f; letterSpacing = 0.1f; typeface = Typeface.DEFAULT_BOLD; setTextColor(Color.rgb(110, 215, 255)) }
        val sx = TextView(ctx).apply {
            text = "✕"; textSize = 14f; setTextColor(Color.argb(190, 255, 255, 255))
            val p = dp(ctx, 4f).toInt(); setPadding(p * 3, 0, 0, p)
            setOnClickListener { sideClose?.invoke() }
        }
        val sChat = TextView(ctx).apply {
            text = "💬"; textSize = 14f; setTextColor(Color.argb(190, 255, 255, 255))
            val p = dp(ctx, 4f).toInt(); setPadding(p * 3, 0, p, p)
            setOnClickListener { sideChat?.invoke() }
            visibility = View.GONE
        }
        val top = LinearLayout(ctx).apply {
            orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL
            addView(sHead, LinearLayout.LayoutParams(0, -2, 1f)); addView(sChat); addView(sx)
        }
        sideChatBtn = sChat
        val sBody = TextView(ctx).apply { setTextColor(Color.WHITE); textSize = 17f; setLineSpacing(0f, 1.12f) }
        val sScroll = Scroll(ctx, (sh * 0.42f).toInt()).apply { addView(sBody) }
        val sDe = TextView(ctx).apply {
            setTextColor(Color.argb(160, 200, 215, 235)); textSize = 12f; maxLines = 2; ellipsize = TextUtils.TruncateAt.START
            setTypeface(typeface, Typeface.ITALIC); visibility = View.GONE
        }
        val sc = LinearLayout(ctx).apply {
            orientation = LinearLayout.VERTICAL
            val ph = dp(ctx, 14f).toInt(); val pv = dp(ctx, 10f).toInt(); setPadding(ph, pv, ph, pv)
            background = panel(ctx); elevation = dp(ctx, 8f)
            addView(top); addView(sScroll, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(ctx, 3f).toInt() })
            addView(sDe, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(ctx, 4f).toInt() })
            visibility = View.GONE
        }
        side = sc; sideHead = sHead; sideBody = sBody; sideDe = sDe; sideScroll = sScroll
        val sideW = minOf(dp(ctx, 290f).toInt(), sw - size - dp(ctx, 36f).toInt())
        val sl = LinearLayout(ctx).apply {
            orientation = LinearLayout.VERTICAL
            addView(cd, LinearLayout.LayoutParams(-2, -2))
            addView(sc, LinearLayout.LayoutParams(sideW, -2).apply { topMargin = dp(ctx, 6f).toInt() })
        }
        slot = sl

        // docked handle: a thin see-through bar (wider invisible touch area)
        val tb = View(ctx).apply {
            val bar = GradientDrawable().apply { cornerRadius = dp(ctx, 4f); setColor(Color.argb(95, 255, 255, 255)) }
            background = InsetDrawable(bar, dp(ctx, 8f).toInt(), 0, dp(ctx, 8f).toInt(), 0)
            visibility = View.GONE
        }
        tab = tb

        val box = LinearLayout(ctx)
        val p = WindowManager.LayoutParams(-2, -2,
            if (a11y) WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY else WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
            WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS, PixelFormat.TRANSLUCENT)
        Stealth.prepare(p)
        params = p
        root = box

        var downX = 0f; var downY = 0f; var sx0 = 0; var sy0 = 0; var moved = false; var held = false
        val longPress = Runnable {
            if (!moved) { held = true; menu(appCtx) }
        }
        o.setOnTouchListener { _, e ->
            when (e.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    downX = e.rawX; downY = e.rawY; sx0 = ox; sy0 = oy; moved = false; held = false
                    main.removeCallbacks(autoDock); main.postDelayed(longPress, 700)
                    o.animate().scaleX(0.92f).scaleY(0.92f).setDuration(90).start()
                }
                MotionEvent.ACTION_MOVE -> {
                    if (!held && Math.abs(e.rawX - downX) + Math.abs(e.rawY - downY) > dp(ctx, 8f)) { moved = true; main.removeCallbacks(longPress) }
                    if (moved) { ox = (sx0 + (e.rawX - downX)).toInt().coerceIn(0, sw - size); oy = (sy0 + (e.rawY - downY)).toInt().coerceIn(0, sh - size); position() }
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    o.animate().scaleX(1f).scaleY(1f).setDuration(160).setInterpolator(OvershootInterpolator()).start()
                    main.removeCallbacks(longPress)
                    if (held) {
                        held = false
                    } else if (moved) {
                        val c = ox + size / 2
                        docked = if (!busy() && c < sw * 0.08) "left" else if (!busy() && c > sw * 0.92) "right" else null
                        save(); layout(); scheduleDock()
                    } else if (e.actionMasked == MotionEvent.ACTION_UP && e.eventTime - e.downTime < 700) {
                        val s = LinkService.instance
                        if (s == null) Toast.makeText(appCtx, "Open the Jarvis app once to start it.", Toast.LENGTH_SHORT).show() else s.talkFromBubble()
                    }
                }
            }
            true
        }
        var tX = 0f; var tY = 0f; var ty0 = 0; var tMoved = false
        tb.setOnTouchListener { _, e ->
            when (e.actionMasked) {
                MotionEvent.ACTION_DOWN -> { tX = e.rawX; tY = e.rawY; ty0 = oy; tMoved = false }
                MotionEvent.ACTION_MOVE -> {
                    if (Math.abs(e.rawY - tY) > dp(ctx, 8f)) { tMoved = true; oy = (ty0 + (e.rawY - tY)).toInt().coerceIn(0, sh - size); position() }
                    val inward = if (docked == "right") tX - e.rawX else e.rawX - tX
                    if (inward > dp(ctx, 30f)) { tX = if (docked == "right") -1e6f else 1e6f; undock() }
                }
                MotionEvent.ACTION_UP -> { if (tMoved) save() else if (Math.abs(e.rawX - tX) < dp(ctx, 12f)) undock() }
            }
            true
        }
        try {
            layout(add = true)
            Stealth.watch("bubble", box, w, p)
            box.alpha = 0f; box.animate().alpha(1f).setDuration(220).start()
        } catch (_: Exception) { clearRefs() }
        o.set(state)
        scheduleDock()
    }

    private fun save() = appRef?.getSharedPreferences("bubble", 0)?.edit()?.putInt("ox", ox)?.putInt("oy", oy)?.putString("dock", docked)?.apply()

    private fun scheduleDock() { main.removeCallbacks(autoDock); if (!busy() && docked == null) main.postDelayed(autoDock, 5000) }

    private fun undock() {
        val ctx = appRef ?: return
        docked = null
        val m = dp(ctx, 12f).toInt()
        ox = if (ox + size / 2 < sw / 2) m else sw - size - m
        save(); layout(); scheduleDock()
    }

    /** Which side the text goes, from where the orb is. */
    private fun pickMode() = when {
        ox + size / 2 > sw * 0.6 -> "R"
        ox + size / 2 < sw * 0.4 -> "L"
        oy + size / 2 > sh * 0.55 -> "MB"
        else -> "MT"
    }

    /** Arranges orb / text / handle for the current place and state, then positions the window. */
    private fun layout(add: Boolean = false) {
        val r = root ?: return; val o = orb ?: return; val sl = slot ?: return; val tb = tab ?: return
        val ctx = r.context
        val dock = docked?.takeIf { !busy() }
        val m = if (dock != null) "D" + dock else pickMode()
        if (m != mode) {
            mode = m
            r.removeAllViews()
            if (dock != null) {
                r.orientation = LinearLayout.HORIZONTAL
                r.setPadding(0, 0, 0, 0)
                tb.visibility = View.VISIBLE
                r.addView(tb, LinearLayout.LayoutParams(dp(ctx, 22f).toInt(), dp(ctx, 64f).toInt()))
            } else {
                tb.visibility = View.GONE
                r.setPadding(pad, pad, pad, pad)
                val gap = dp(ctx, 8f).toInt()
                val op = LinearLayout.LayoutParams(size, size)
                val lp = LinearLayout.LayoutParams(-2, -2)
                when (m) {
                    "R" -> { r.orientation = LinearLayout.HORIZONTAL; r.gravity = Gravity.TOP; sl.gravity = Gravity.END; lp.rightMargin = gap; r.addView(sl, lp); r.addView(o, op) }
                    "L" -> { r.orientation = LinearLayout.HORIZONTAL; r.gravity = Gravity.TOP; sl.gravity = Gravity.START; lp.leftMargin = gap; r.addView(o, op); r.addView(sl, lp) }
                    "MT" -> { r.orientation = LinearLayout.VERTICAL; r.gravity = Gravity.START; sl.gravity = Gravity.START; lp.topMargin = gap; r.addView(o, op); r.addView(sl, lp) }
                    else -> { r.orientation = LinearLayout.VERTICAL; r.gravity = Gravity.START; sl.gravity = Gravity.START; lp.bottomMargin = gap; r.addView(sl, lp); r.addView(o, op) }
                }
                for (i in 0 until sl.childCount) (sl.getChildAt(i).layoutParams as? LinearLayout.LayoutParams)?.gravity = sl.gravity
            }
        }
        position(add)
    }

    /** Exact widths: a wrap-content overlay window didn't grow when the text box appeared (the box was squashed to
     *  its padding on the owner's phone), so the window and the box get their sizes from here. */
    private fun sizeSlot(ctx: Context, p: WindowManager.LayoutParams) {
        val sl = slot ?: return
        if (mode.startsWith("D")) { p.width = WindowManager.LayoutParams.WRAP_CONTENT; return }
        val gap = dp(ctx, 8f).toInt(); val edge = dp(ctx, 8f).toInt(); val maxW = dp(ctx, 290f).toInt()
        val room = when (mode) {
            "R" -> ox - gap - pad - edge
            "L" -> sw - (ox + size) - gap - pad - edge
            else -> sw - ox - pad - edge
        }.coerceIn(dp(ctx, 120f).toInt(), maxW)
        // the box fits its text (small for "Listening", growing with longer text up to the room there is)
        var w = 0
        val unspec = View.MeasureSpec.makeMeasureSpec(0, View.MeasureSpec.UNSPECIFIED)
        val atMost = View.MeasureSpec.makeMeasureSpec(room, View.MeasureSpec.AT_MOST)
        card?.takeIf { it.visibility == View.VISIBLE }?.let { c ->
            // measured from the text itself (Android's measure pass returned zero width inside the overlay)
            fun textW(t: TextView?): Float {
                if (t == null || t.visibility != View.VISIBLE) return 0f
                val raw = (t.text ?: "").toString().let { if (t.isAllCaps) it.uppercase() else it }
                return raw.split('\n').maxOfOrNull { t.paint.measureText(it) } ?: 0f
            }
            val padH = c.paddingLeft + c.paddingRight
            var need = maxOf(textW(label), textW(caption)).toInt() + padH + dp(ctx, 4f).toInt()
            if (buttons?.visibility == View.VISIBLE) need = maxOf(need, dp(ctx, 200f).toInt())
            val cw = need.coerceIn(dp(ctx, 96f).toInt(), room)
            (c.layoutParams as? LinearLayout.LayoutParams)?.let { it.width = cw; c.layoutParams = it }
            caption?.maxWidth = cw - padH
            w = maxOf(w, cw)
        }
        side?.takeIf { it.visibility == View.VISIBLE }?.let { sc ->
            (sc.layoutParams as? LinearLayout.LayoutParams)?.let { it.width = LinearLayout.LayoutParams.WRAP_CONTENT; sc.layoutParams = it }
            sc.measure(atMost, unspec); w = maxOf(w, minOf(room, sc.measuredWidth))
            (sc.layoutParams as? LinearLayout.LayoutParams)?.let { it.width = w; sc.layoutParams = it }
        }
        val shown = w > 0
        (sl.layoutParams as? LinearLayout.LayoutParams)?.let { it.width = if (shown) w else 0; sl.layoutParams = it }
        p.width = when {
            !shown -> pad * 2 + size
            mode == "R" || mode == "L" -> pad * 2 + size + gap + w
            else -> pad * 2 + maxOf(size, w)
        }
    }

    /** Text appeared or went away: new window size. */
    private fun resize() { if (!mode.startsWith("D")) position() }

    /** Window position so the orb stays exactly at (ox, oy) whatever grows next to it. */
    private fun position(add: Boolean = false) {
        val p = params ?: return; val r = root ?: return
        sizeSlot(r.context, p)
        when (mode) {
            "Dleft" -> { p.gravity = Gravity.TOP or Gravity.START; p.x = 0; p.y = oy }
            "Dright" -> { p.gravity = Gravity.TOP or Gravity.END; p.x = 0; p.y = oy }
            "R" -> { p.gravity = Gravity.TOP or Gravity.END; p.x = sw - (ox + size) - pad; p.y = oy - pad }
            "L", "MT" -> { p.gravity = Gravity.TOP or Gravity.START; p.x = ox - pad; p.y = oy - pad }
            else -> { p.gravity = Gravity.BOTTOM or Gravity.START; p.x = ox - pad; p.y = sh - (oy + size) - pad }
        }
        try { if (add) wm?.addView(r, p) else wm?.updateViewLayout(r, p) } catch (e: Exception) { if (add) throw e }
    }

    // ---------------- text card ----------------
    private fun showCard(title: String, text: String?) {
        val c = card ?: return
        main.removeCallbacks(hideCard); main.removeCallbacks(autoDock)
        if (mode.startsWith("D")) layout()
        label?.text = title
        caption?.text = text ?: ""
        caption?.visibility = if (text.isNullOrBlank()) View.GONE else View.VISIBLE   // before measuring: the width follows the text
        if (!asking) buttons?.visibility = View.GONE
        captionScroll?.follow()
        if (c.visibility == View.VISIBLE) resize()
        if (c.visibility != View.VISIBLE) {
            c.alpha = 0f; c.visibility = View.VISIBLE
            resize()
            c.animate().alpha(1f).setDuration(180).start()
        }
    }

    private fun afterQuiet() { if (!busy()) { layout(); scheduleDock() }; if (temp) main.postDelayed(hideTemp, 400) }

    private fun fadeCard() {
        val c = card ?: return
        if (asking) return
        c.animate().alpha(0f).setDuration(200).withEndAction { if (!asking) { card?.visibility = View.GONE; resize(); afterQuiet() } }.start()
    }

    /** Talk was cancelled (second tap): the text goes away at once. */
    fun dismissNow() = main.post {
        state = "idle"; orb?.set("idle")
        main.removeCallbacks(hideCard)
        if (!asking) { card?.animate()?.cancel(); card?.visibility = View.GONE; resize() }
        afterQuiet()
    }

    /** Every conversation step (same calls as the lock-screen view). */
    fun update(st: String, heard: String?, said: String?) = main.post {
        state = if (st == "done") "idle" else st
        if (root == null) return@post
        orb?.set(state)
        if (state != "idle") { main.removeCallbacks(autoDock); if (mode.startsWith("D")) layout() }
        if (asking) return@post
        when (st) {
            "listening" -> showCard("Listening", null)
            "thinking" -> showCard("Thinking", heard?.takeIf { it.isNotBlank() })
            "speaking" -> showCard("Jarvis", said?.takeIf { it.isNotBlank() } ?: heard)
            "done" -> main.postDelayed(hideCard, 4000)
        }
    }

    fun partial(text: String) = main.post { if (root != null && state == "listening" && !asking) showCard("Listening", text) }

    // ---------------- question with Yes / No ----------------
    fun ask(c: Context, title: String, sub: String, onYes: () -> Unit, onNo: () -> Unit): Boolean {
        val ctx = c.applicationContext
        if (!canDraw(ctx)) return false
        main.post {
            if (root == null) { temp = !wanted(ctx); attach(ctx) }
            val b = buttons ?: return@post
            val bctx = b.context
            asking = true
            b.removeAllViews()
            b.orientation = LinearLayout.HORIZONTAL; b.gravity = Gravity.END
            fun btn(t: String, primary: Boolean, click: () -> Unit) = TextView(bctx).apply {
                text = t; textSize = 15f; typeface = Typeface.DEFAULT_BOLD; gravity = Gravity.CENTER
                setTextColor(if (primary) Color.rgb(8, 20, 40) else Color.WHITE)
                val ph = dp(bctx, 20f).toInt(); val pv = dp(bctx, 8f).toInt(); setPadding(ph, pv, ph, pv)
                background = GradientDrawable().apply { cornerRadius = dp(bctx, 18f); setColor(if (primary) Color.rgb(110, 215, 255) else Color.argb(45, 255, 255, 255)) }
                setOnClickListener { click() }
            }
            b.addView(btn("No", false) { endAsk(); onNo() }, LinearLayout.LayoutParams(-2, -2).apply { rightMargin = dp(bctx, 8f).toInt() })
            b.addView(btn("Yes", true) { endAsk(); onYes() })
            b.visibility = View.VISIBLE
            showCard(title, sub)
        }
        return true
    }

    private val menuTimeout = Runnable { if (asking) endAsk() }

    /** Long-press on the orb: 📄 resume for the job on the screen, hide the bubble, close. */
    private fun menu(appCtx: Context) {
        val b = buttons ?: return
        val bctx = b.context
        asking = true
        b.removeAllViews()
        b.orientation = LinearLayout.VERTICAL; b.gravity = Gravity.START
        fun item(t: String, primary: Boolean, click: () -> Unit) = TextView(bctx).apply {
            text = t; textSize = 15f; typeface = Typeface.DEFAULT_BOLD; gravity = Gravity.START or Gravity.CENTER_VERTICAL
            setTextColor(if (primary) Color.rgb(8, 20, 40) else Color.WHITE)
            val ph = dp(bctx, 16f).toInt(); val pv = dp(bctx, 9f).toInt(); setPadding(ph, pv, ph, pv)
            background = GradientDrawable().apply { cornerRadius = dp(bctx, 16f); setColor(if (primary) Color.rgb(110, 215, 255) else Color.argb(45, 255, 255, 255)) }
            setOnClickListener { main.removeCallbacks(menuTimeout); endAsk(); click() }
        }
        val lp = { LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(bctx, 6f).toInt() } }
        b.addView(item("📄  Resume for this job", true) {
            // the card is gone first, so the screenshot shows the job and not the menu
            main.postDelayed({ ResumeJob.fromScreen(appCtx) }, 350)
        }, lp())
        b.addView(item("🙈  Hide the bubble", false) {
            hide(appCtx); Toast.makeText(appCtx, "Jarvis bubble hidden. Say \"show the bubble\" to pin it again.", Toast.LENGTH_LONG).show()
        }, lp())
        b.addView(item("✕  Close", false) {}, lp())
        b.visibility = View.VISIBLE
        showCard("Jarvis", null)
        main.removeCallbacks(menuTimeout); main.postDelayed(menuTimeout, 10_000)
    }

    private fun endAsk() {
        asking = false
        buttons?.visibility = View.GONE
        main.removeCallbacks(hideCard); card?.animate()?.cancel(); card?.visibility = View.GONE
        resize()
        afterQuiet()
    }

    fun askDone() = main.post { if (asking) endAsk() }

    // ---------------- call captions ----------------
    private var sideClose: (() -> Unit)? = null
    private var sideChat: (() -> Unit)? = null
    private var sideChatBtn: TextView? = null
    private var lastBody: CharSequence = ""

    /** onChat (optional): 💬 next to ✕ opens / closes the meeting assistant. */
    fun captions(c: Context, head: String, body: CharSequence, de: String, onClose: () -> Unit, onChat: (() -> Unit)? = null) {
        val ctx = c.applicationContext
        main.post {
            if (root == null) { if (!canDraw(ctx)) return@post; temp = !wanted(ctx); attach(ctx) }
            val sc = side ?: return@post
            sideClose = onClose; sideOn = true; sideChat = onChat
            sideChatBtn?.visibility = if (onChat != null) View.VISIBLE else View.GONE
            main.removeCallbacks(autoDock)
            if (mode.startsWith("D")) layout()
            sideHead?.text = head
            val grew = body.length > lastBody.length + 3 && !body.toString().startsWith(lastBody.toString().removeSuffix(" …"))
            sideBody?.text = body; lastBody = body
            sideScroll?.follow()
            if (sc.visibility == View.VISIBLE) resize()
            sideDe?.text = de; sideDe?.visibility = if (de.isEmpty()) View.GONE else View.VISIBLE
            if (sc.visibility != View.VISIBLE) {
                sc.alpha = 0f; sc.visibility = View.VISIBLE
                resize()
                sc.animate().alpha(1f).setDuration(220).start()
            } else if (grew) {
                sideBody?.alpha = 0.55f; sideBody?.animate()?.alpha(1f)?.setDuration(220)?.start()
            }
        }
    }

    fun captionsDone() = main.post {
        sideOn = false; sideClose = null; lastBody = ""
        val sc = side ?: return@post
        sc.animate().alpha(0f).setDuration(200).withEndAction { if (!sideOn) { side?.visibility = View.GONE; resize(); afterQuiet() } }.start()
    }

    /** Scroll box with a maximum height that keeps showing the newest text, unless the owner scrolled in the last 4 s. */
    private class Scroll(ctx: Context, private val maxH: Int) : ScrollView(ctx) {
        private var touchedAt = 0L
        init { isVerticalScrollBarEnabled = true; isFillViewport = false; overScrollMode = OVER_SCROLL_NEVER }
        override fun onMeasure(w: Int, h: Int) = super.onMeasure(w, MeasureSpec.makeMeasureSpec(maxH, MeasureSpec.AT_MOST))
        @SuppressLint("ClickableViewAccessibility")
        override fun onTouchEvent(e: MotionEvent): Boolean { touchedAt = System.currentTimeMillis(); return super.onTouchEvent(e) }
        override fun onInterceptTouchEvent(e: MotionEvent): Boolean { touchedAt = System.currentTimeMillis(); return super.onInterceptTouchEvent(e) }
        fun follow() { if (System.currentTimeMillis() - touchedAt > 4000) post { fullScroll(View.FOCUS_DOWN) } }
    }

    // ---------------- suggested replies (call translate): separate full-width box at the top ----------------
    private var sugRoot: LinearLayout? = null
    private var sugList: LinearLayout? = null
    private var sugScroll: Scroll? = null
    private var sugHead: TextView? = null
    private var sugWm: WindowManager? = null

    /** items = (what to say in their language, meaning); empty + thinking=true shows "Thinking of replies…". */
    private var sugPauseCb: ((Boolean) -> Unit)? = null
    private var sugPaused = false
    private var sugPauseBtn: TextView? = null

    /** onPause (optional): ⏸ / ▶ button next to ✕ — pauses the suggestions without closing the box. */
    fun suggest(c: Context, title: String, items: List<Pair<String, String>>, thinking: Boolean, onClose: () -> Unit, onPause: ((Boolean) -> Unit)? = null) {
        val appCtx = c.applicationContext
        main.post {
            if (!canDraw(appCtx)) return@post
            sugPauseCb = onPause
            if (sugRoot == null) {
                sugPaused = false
                val ctx: Context = ScreenReader.instance ?: appCtx
                val w = ctx.getSystemService(WindowManager::class.java); sugWm = w
                val head = TextView(ctx).apply { textSize = 11f; letterSpacing = 0.1f; typeface = Typeface.DEFAULT_BOLD; setTextColor(Color.rgb(140, 240, 190)) }
                val x = TextView(ctx).apply {
                    text = "✕"; textSize = 16f; setTextColor(Color.argb(200, 255, 255, 255))
                    val p = dp(ctx, 6f).toInt(); setPadding(p * 2, p, p, p)
                }
                val pause = TextView(ctx).apply {
                    text = "⏸"; textSize = 16f; setTextColor(Color.argb(200, 255, 255, 255))
                    val p = dp(ctx, 6f).toInt(); setPadding(p * 2, p, p, p)
                }
                val top = LinearLayout(ctx).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL; addView(head, LinearLayout.LayoutParams(0, -2, 1f)); addView(pause); addView(x) }
                sugPauseBtn = pause
                pause.setOnClickListener {
                    val cb = sugPauseCb ?: return@setOnClickListener
                    sugPaused = !sugPaused
                    pause.text = if (sugPaused) "▶" else "⏸"
                    sugHead?.text = sugTitle + if (sugPaused) "  ·  paused" else ""
                    cb(sugPaused)
                }
                val list = LinearLayout(ctx).apply { orientation = LinearLayout.VERTICAL }
                val scroll = Scroll(ctx, (ctx.resources.displayMetrics.heightPixels * 0.3f).toInt()).apply { addView(list) }
                val box = LinearLayout(ctx).apply {
                    orientation = LinearLayout.VERTICAL
                    val ph = dp(ctx, 16f).toInt(); val pv = dp(ctx, 10f).toInt(); setPadding(ph, pv, ph / 2, pv + 4)
                    background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM, intArrayOf(Color.argb(240, 16, 34, 34), Color.argb(240, 8, 18, 22))).apply {
                        cornerRadius = dp(ctx, 20f); setStroke(dp(ctx, 1f).toInt(), Color.argb(100, 120, 240, 190))
                    }
                    addView(top); addView(scroll, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(ctx, 2f).toInt(); rightMargin = dp(ctx, 8f).toInt() })
                }
                val width = (ctx.resources.displayMetrics.widthPixels - dp(ctx, 24f)).toInt()
                val p = WindowManager.LayoutParams(width, -2,
                    if (ScreenReader.instance != null) WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY else WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
                    WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE, PixelFormat.TRANSLUCENT).apply {
                    gravity = Gravity.TOP or Gravity.CENTER_HORIZONTAL
                    y = appCtx.getSharedPreferences("bubble", 0).getInt("sugY", dp(ctx, 60f).toInt())
                }
                var dY = 0f; var y0 = 0
                head.setOnTouchListener { _, e ->
                    when (e.actionMasked) {
                        MotionEvent.ACTION_DOWN -> { dY = e.rawY; y0 = p.y }
                        MotionEvent.ACTION_MOVE -> { p.y = (y0 + (e.rawY - dY)).toInt().coerceAtLeast(0); try { w.updateViewLayout(box, p) } catch (_: Exception) {} }
                        MotionEvent.ACTION_UP -> appCtx.getSharedPreferences("bubble", 0).edit().putInt("sugY", p.y).apply()
                    }
                    true
                }
                Stealth.prepare(p)
                try {
                    box.alpha = 0f; w.addView(box, p); box.animate().alpha(1f).setDuration(200).start()
                    Stealth.watch("suggest", box, w, p)
                    sugRoot = box; sugList = list; sugScroll = scroll; sugHead = head
                } catch (_: Exception) { return@post }
                x.setOnClickListener { removeSuggest(); onClose() }
            }
            sugTitle = title
            sugPauseBtn?.visibility = if (onPause != null) View.VISIBLE else View.GONE
            sugHead?.text = title + if (sugPaused) "  ·  paused" else if (thinking) "  ·  thinking…" else ""
            val list = sugList ?: return@post
            if (items.isNotEmpty() || list.childCount == 0) {
                list.removeAllViews()
                val ctx = list.context
                if (items.isEmpty()) list.addView(TextView(ctx).apply { text = "Replies appear after they say something."; textSize = 13f; setTextColor(Color.argb(150, 255, 255, 255)) })
                items.forEachIndexed { i, (say, meaning) ->
                    list.addView(TextView(ctx).apply { text = say; textSize = 18f; setTextColor(Color.WHITE); typeface = Typeface.DEFAULT_BOLD },
                        LinearLayout.LayoutParams(-1, -2).apply { topMargin = if (i == 0) dp(ctx, 4f).toInt() else dp(ctx, 10f).toInt() })
                    if (meaning.isNotBlank()) list.addView(TextView(ctx).apply { text = meaning; textSize = 13f; setTextColor(Color.argb(170, 200, 230, 220)) })
                }
                list.alpha = 0.5f; list.animate().alpha(1f).setDuration(200).start()
                sugScroll?.post { sugScroll?.scrollTo(0, 0) }
            }
        }
    }

    fun suggestDone() = main.post { removeSuggest() }

    private var sugTitle = ""

    private fun removeSuggest() {
        val r = sugRoot ?: return
        sugRoot = null; sugList = null; sugScroll = null; sugHead = null; sugPauseBtn = null; sugPaused = false
        Stealth.forget(r)
        try { sugWm?.removeView(r) } catch (_: Exception) {}
    }

    /**
     * The orb. Idle: the Jarvis app icon (arc reactor), completely still. Listening / thinking / speaking: the same
     * reactor animation as the Jarvis app page (jarvis.js orbLoop): glow, four rotating rings, 48 ticks, bright core.
     */
    private class Orb(ctx: Context) : View(ctx) {
        private val icon = ctx.getDrawable(R.drawable.ic_launcher_foreground)
        private val bg = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.rgb(6, 12, 24) }
        private val edge = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE; color = Color.argb(110, 95, 243, 255) }
        private val fill = Paint(Paint.ANTI_ALIAS_FLAG)
        private val ring = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE; strokeCap = Paint.Cap.ROUND }
        private val rect = RectF()
        private var st = "idle"
        private var t = 0f
        private var glow = 0.12f
        private var lastNs = 0L
        private val anim = ValueAnimator.ofFloat(0f, 1f).apply {
            duration = 1000; repeatCount = ValueAnimator.INFINITE; interpolator = LinearInterpolator()
            addUpdateListener {
                val now = System.nanoTime()
                if (lastNs != 0L) t += (now - lastNs) / 1e9f
                lastNs = now
                invalidate()
            }
        }
        init { setLayerType(LAYER_TYPE_HARDWARE, null) }

        fun set(s: String) {
            st = s
            if (s == "idle") { anim.cancel(); lastNs = 0L; glow = 0.12f; invalidate() }
            else if (!anim.isRunning) { lastNs = 0L; anim.start() }
        }
        fun stop() = anim.cancel()
        override fun onDetachedFromWindow() { anim.cancel(); super.onDetachedFromWindow() }

        private fun hsla(h: Float, s: Float, l: Float, a: Float): Int {
            val c = Color.HSVToColor(floatArrayOf(h, s, 1f))
            // HSL lightness -> mix with white above 50 %
            val mix = ((l - 0.5f) * 2f).coerceIn(0f, 1f)
            val r = (Color.red(c) + (255 - Color.red(c)) * mix).toInt()
            val g = (Color.green(c) + (255 - Color.green(c)) * mix).toInt()
            val b = (Color.blue(c) + (255 - Color.blue(c)) * mix).toInt()
            return Color.argb((a.coerceIn(0f, 1f) * 255).toInt(), r, g, b)
        }

        override fun onDraw(c: Canvas) {
            val W = minOf(width, height).toFloat(); val R = W / 2f
            val cx = width / 2f; val cy = height / 2f
            if (st == "idle") {
                // the app icon on its dark disc
                c.drawCircle(cx, cy, R * 0.98f, bg)
                edge.strokeWidth = R * 0.04f; c.drawCircle(cx, cy, R * 0.96f, edge)
                icon?.let { val pad = -(R * 0.42f).toInt(); it.setBounds(pad, pad, width - pad, height - pad); it.draw(c) }
                return
            }
            val target = when (st) { "listening" -> 0.45f + 0.25f * Math.abs(Math.sin(t * 5.0)).toFloat(); "speaking" -> 0.35f + 0.25f * Math.abs(Math.sin(t * 9.0)).toFloat(); "thinking" -> 0.3f; else -> 0.12f }
            glow += (target - glow) * 0.2f
            val hue = if (st == "thinking") 195f + 20f * Math.sin(t * 4.0).toFloat() else 190f
            c.drawCircle(cx, cy, R * 0.98f, bg)
            fill.shader = RadialGradient(cx, cy, R, intArrayOf(hsla(hue, 1f, 0.7f, 0.55f * glow + 0.15f), hsla(hue, 1f, 0.55f, 0.18f * glow), Color.TRANSPARENT), floatArrayOf(0.1f, 0.45f, 1f), Shader.TileMode.CLAMP)
            c.drawCircle(cx, cy, R, fill)
            val k = W / 360f
            for (spec in arrayOf(floatArrayOf(0.86f, 2f, 0.3f, 1f, 1f), floatArrayOf(0.74f, 5f, 0.55f, -1.4f, 10f), floatArrayOf(0.6f, 3f, 0.75f, 2.2f, 1f), floatArrayOf(0.46f, 8f, 0.9f, -0.7f, 3f))) {
                val (r, w, a, sp, segsF) = spec.toList(); val segs = segsF.toInt()
                ring.color = hsla(hue, 1f, 0.62f + 0.2f * glow, a); ring.strokeWidth = maxOf(1.5f, w * k * 1.6f)
                rect.set(cx - R * r, cy - R * r, cx + R * r, cy + R * r)
                val seg = 360f / segs
                for (i in 0 until segs) {
                    val s0 = Math.toDegrees((t * sp * (if (st == "thinking") 2.4f else 1f)).toDouble()).toFloat() + i * seg
                    c.drawArc(rect, s0, if (segs > 1) seg - 10f else 359.9f, false, ring)
                }
            }
            ring.color = hsla(hue, 1f, 0.7f, 0.45f); ring.strokeWidth = maxOf(1.2f, 2f * k * 1.6f)
            for (i in 0 until 48) {
                val ang = i / 48.0 * Math.PI * 2 + t * 0.2
                val len = (5 + 26 * glow * (0.6 + 0.4 * Math.sin(i * 1.7 + t * 8))).toFloat() * k * 1.4f
                val r0 = R * 0.9f
                c.drawLine(cx + Math.cos(ang).toFloat() * (r0 - len * 0.3f), cy + Math.sin(ang).toFloat() * (r0 - len * 0.3f),
                    cx + Math.cos(ang).toFloat() * r0, cy + Math.sin(ang).toFloat() * r0, ring)
            }
            fill.shader = RadialGradient(cx, cy, R * 0.32f, intArrayOf(Color.WHITE, hsla(hue, 1f, 0.8f, 1f), hsla(hue, 1f, 0.5f, 0f)), floatArrayOf(0f, 0.35f, 1f), Shader.TileMode.CLAMP)
            c.drawCircle(cx, cy, R * (0.26f + 0.06f * glow), fill)
        }
    }
}
