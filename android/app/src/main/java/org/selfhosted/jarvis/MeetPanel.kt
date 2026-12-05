package org.selfhosted.jarvis

import android.annotation.SuppressLint
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.PixelFormat
import android.graphics.Rect
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.WindowInsets
import android.view.WindowManager
import android.view.inputmethod.InputMethodManager
import android.webkit.JavascriptInterface
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import kotlin.concurrent.thread

/**
 * Meeting assistant on the phone (owner 2026-11-21: same as the laptop's chat panel): a floating, movable, resizable
 * window with the meeting's live captions, suggested replies (streamed, one block per heard line, ⏸ pauses them),
 * a chat with the AI (markdown + images, copy buttons), a Context box (remembered, used by suggestions and answers),
 * 📷 Read screen and ✂ Area (screenshot / part of the screen to the AI), and every meeting saved (earlier meetings
 * can be opened read-only). The page is assets/meet/panel.html in a WebView; this object is the window around it.
 *
 * Typing: an overlay window normally can't take the keyboard (FLAG_NOT_FOCUSABLE, so the meeting app keeps it).
 * When a text field is touched the window becomes focusable for as long as the owner types, and goes back to
 * not-focusable on any other touch, a touch outside, Back, or after sending. If Android still doesn't give the
 * window focus, a small typing dialog opens instead (TypeActivity).
 * Hidden from screenshots / recordings / screen sharing by Stealth (skip-screenshot flag).
 */
object MeetPanel {
    private val main = Handler(Looper.getMainLooper())
    private lateinit var app: Context
    private fun sp() = app.getSharedPreferences("meetpanel", 0)
    private fun dp(v: Float) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, app.resources.displayMetrics)
    const val HOST = "jarvis-meet.local"

    fun init(ctx: Context) { if (!::app.isInitialized) { app = ctx.applicationContext; Stealth.init(app) } }

    // ---------------- saved meetings: files/meetings/<id>/chat.jsonl + context.txt + images ----------------
    class MeetLog(val id: String) {
        val dir get() = File(root(), id)
        private var images = 0
        fun add(it: JSONObject) = synchronized(this) { try { File(dir, "chat.jsonl").appendText(it.toString() + "\n") } catch (_: Exception) {} }
        fun load(): MutableList<JSONObject> {
            val list = ArrayList<JSONObject>(); val at = HashMap<String, Int>()
            try {
                File(dir, "chat.jsonl").takeIf { it.isFile }?.forEachLine { l ->
                    val o = try { JSONObject(l) } catch (_: Exception) { return@forEachLine }
                    val i = at[o.optString("id")]
                    if (i != null) list[i] = o else { at[o.optString("id")] = list.size; list.add(o) }
                }
            } catch (_: Exception) {}
            return list
        }
        var context: String
            get() = try { File(dir, "context.txt").takeIf { it.isFile }?.readText() ?: "" } catch (_: Exception) { "" }
            set(v) { try { File(dir, "context.txt").writeText(v) } catch (_: Exception) {} }
        fun saveImage(b: ByteArray, ext: String): String {
            var f: File
            synchronized(this) { do { f = File(dir, "img-%03d.%s".format(++images, ext)) } while (f.exists()) }
            f.writeBytes(b)
            return "https://$HOST/${Uri.encode(id)}/${f.name}"
        }
        companion object {
            fun root() = File(app.filesDir, "meetings").apply { mkdirs() }
            fun create(what: String): MeetLog {
                val safe = what.filter { it.isLetterOrDigit() || it == ' ' || it == '-' }.trim().replace(' ', '-').take(30).ifEmpty { "chat" }
                val base = java.text.SimpleDateFormat("yyyy-MM-dd_HHmm", java.util.Locale.US).format(java.util.Date()) + "_" + safe
                var n = base; var i = 2
                while (File(root(), n).exists()) n = base + "-" + i++
                File(root(), n).mkdirs()
                return MeetLog(n)
            }
            fun open(id: String?): MeetLog? = if (id.isNullOrEmpty() || id.contains("..") || id.contains('/')) null else File(root(), id).takeIf { it.isDirectory }?.let { MeetLog(id) }
            fun list(): List<String> = (root().list()?.toList() ?: emptyList()).sortedDescending().take(200)
            fun title(id: String): String {
                val p = id.split('_', limit = 3)
                return try {
                    val d = java.text.SimpleDateFormat("yyyy-MM-ddHHmm", java.util.Locale.US).parse(p[0] + p[1])!!
                    java.text.SimpleDateFormat("d MMM HH:mm", java.util.Locale.ENGLISH).format(d) + " · " + (p.getOrNull(2)?.replace('-', ' ') ?: "chat")
                } catch (_: Exception) { id }
            }
        }
    }

    // ---------------- state ----------------
    private var current: MeetLog? = null      // the live (or latest) meeting
    private var currentApp = ""
    private var endedAt = 0L
    private var viewing: String? = null       // a saved meeting opened read-only
    private val items = ArrayList<JSONObject>()   // current meeting's entries
    private val captions = ArrayList<String>()   // "their words (translation)" for the AI
    @Volatile var live = false; private set
    private var autoOpened = false
    var paused = false; private set
    var onPause: ((Boolean) -> Unit)? = null
    private var seq = 0
    private fun newId() = java.lang.Long.toString(System.currentTimeMillis(), 36) + (++seq)

    fun notes(): String = sp().getString("notes", "") ?: ""

    /** A meeting / call starts being translated. */
    fun begin(appName: String, open: Boolean) = main.post {
        val same = current != null && currentApp == appName && System.currentTimeMillis() - endedAt < 60_000
        if (!same) {
            current = MeetLog.create(appName).also { it.context = notes() }
            items.clear(); captions.clear()
        }
        currentApp = appName; live = true; viewing = null; paused = false
        if (open && root == null) { autoOpened = true; show() }
        sendMeetings(); sendEntries(); sendStatus(); sendPaused()
    }

    fun end() = main.post {
        if (!live) return@post
        live = false; endedAt = System.currentTimeMillis()
        sendMeetings(); sendStatus()
        if (autoOpened && !focused) hide()
    }

    private fun ensureSession(): MeetLog = current ?: MeetLog.create("chat").also {
        it.context = notes(); current = it; currentApp = "chat"; items.clear(); captions.clear(); main.post { sendMeetings() }
    }

    private fun put(it: JSONObject, save: Boolean = true) {
        val i = items.indexOfFirst { o -> o.optString("id") == it.optString("id") }
        if (i >= 0) items[i] = it else items.add(it)
        while (items.size > 600) items.removeAt(0)
        if (save && !it.optBoolean("pending")) current?.add(it)
        if (viewing == null) send(JSONObject().put("type", if (i >= 0) "update" else "add").put("item", it))
    }

    private fun item(kind: String, text: String) = JSONObject().put("id", newId()).put("t", System.currentTimeMillis()).put("kind", kind).put("text", text)

    // ---------------- captions + suggestions (from CallTranslate) ----------------
    private val capIds = HashMap<Int, String>()

    /** A finished line of theirs (and again when the AI translation replaces the offline one). */
    fun caption(line: Int, shown: String, orig: String) = main.post {
        if (current == null) return@post
        val id = capIds.getOrPut(line) { newId() }
        val o = items.firstOrNull { it.optString("id") == id } ?: item("caption", "").put("id", id)
        o.put("text", shown).put("orig", if (orig != shown) orig else "")
        put(o)
        val c = if (orig != shown && orig.isNotEmpty()) "$orig  ($shown)" else shown
        captions.add(c); while (captions.size > 120) captions.removeAt(0)
        if (capIds.size > 400) capIds.clear()
    }

    /** A new set of suggested replies starts ("Thinking…"): returns its id. */
    fun suggestBegin(): String {
        val o = item("suggest", "").put("pending", true).put("replies", JSONArray())
        main.post { put(o, false) }
        return o.optString("id")
    }

    fun suggestSet(id: String, replies: List<Pair<String, String>>, engine: String, done: Boolean) = main.post {
        val o = items.firstOrNull { it.optString("id") == id } ?: return@post
        o.put("replies", JSONArray(replies.map { JSONObject().put("say", it.first).put("meaning", it.second) })).put("engine", engine).put("pending", !done)
        if (done && replies.isEmpty()) {
            items.remove(o); send(JSONObject().put("type", "remove").put("id", id)); return@post
        }
        put(o, done)
    }

    val wantsSuggestions get() = root != null && !paused

    fun setPaused(p: Boolean) = main.post { if (paused != p) { paused = p; sendPaused(); onPause?.invoke(p) } }

    // ---------------- the window ----------------
    private var wm: WindowManager? = null
    private var root: Frame? = null
    private var web: WebView? = null
    private var lp: WindowManager.LayoutParams? = null
    private var pageReady = false
    private val queue = ArrayList<String>()
    private var stripTitle: TextView? = null
    private var pauseBtn: TextView? = null
    private var a11y = false
    private var sw = 0; private var sh = 0
    val showing get() = root != null

    /** Root that reports touches outside the window and Back (to give the keyboard back). */
    private class Frame(ctx: Context) : FrameLayout(ctx) {
        override fun dispatchTouchEvent(e: MotionEvent): Boolean {
            if (e.actionMasked == MotionEvent.ACTION_OUTSIDE) { unfocus("outside"); return true }
            return super.dispatchTouchEvent(e)
        }
        override fun dispatchKeyEvent(e: KeyEvent): Boolean {
            if (e.keyCode == KeyEvent.KEYCODE_BACK && focused) { if (e.action == KeyEvent.ACTION_UP) unfocus("back"); return true }
            return super.dispatchKeyEvent(e)
        }
    }

    fun show(): Boolean {
        if (!Bubble.canDraw(app)) return false
        main.post { if (root == null) safeAttach() }
        return true
    }

    fun toggle() = main.post { if (root == null) { autoOpened = false; safeAttach() } else hide() }

    /** A WebView problem must never take Jarvis (and call translate) down with it. */
    private fun safeAttach() {
        try { attach() } catch (t: Throwable) {
            CallTranslate.log("assistant window failed: $t")
            root?.let { r -> try { wm?.removeView(r) } catch (_: Exception) {} }
            root = null; web = null; lp = null; pageReady = false
        }
    }

    fun hide() = main.post {
        val r = root ?: return@post
        unfocus("hide")
        Stealth.forget(r)
        try { wm?.removeView(r) } catch (_: Exception) {}
        try { web?.destroy() } catch (_: Exception) {}
        root = null; web = null; lp = null; pageReady = false; queue.clear(); stripTitle = null; pauseBtn = null
        CropOverlay.cancel()
    }

    @SuppressLint("SetJavaScriptEnabled", "ClickableViewAccessibility", "JavascriptInterface")
    private fun attach() {
        val sr = ScreenReader.instance
        a11y = sr != null
        val ctx: Context = sr ?: app
        val w = ctx.getSystemService(WindowManager::class.java); wm = w
        val b = try { w.currentWindowMetrics.bounds } catch (_: Exception) { null }
        sw = b?.width() ?: app.resources.displayMetrics.widthPixels
        sh = b?.height() ?: app.resources.displayMetrics.heightPixels
        val s = sp()
        val p = WindowManager.LayoutParams(
            s.getInt("w", (sw - dp(16f)).toInt()).coerceIn(dp(220f).toInt(), sw),
            s.getInt("h", (sh * 0.42f).toInt()).coerceIn(dp(160f).toInt(), sh),
            if (a11y) WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY else WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
            WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL,
            PixelFormat.TRANSLUCENT).apply {
            gravity = Gravity.TOP or Gravity.START
            x = s.getInt("x", dp(8f).toInt()).coerceIn(0, maxOf(0, sw - width))
            y = s.getInt("y", dp(36f).toInt()).coerceIn(0, maxOf(0, sh - dp(60f).toInt()))
            alpha = s.getFloat("opacity", 0.92f).coerceIn(0.35f, 1f)
            softInputMode = WindowManager.LayoutParams.SOFT_INPUT_ADJUST_NOTHING
        }
        Stealth.prepare(p)
        lp = p

        val fr = Frame(ctx)
        val bg = GradientDrawable().apply { cornerRadius = dp(14f); setColor(Color.parseColor(s.getString("bg", null) ?: "#0a0e18")); setStroke(dp(1f).toInt(), Color.argb(90, 100, 200, 255)) }
        val col = LinearLayout(ctx).apply { orientation = LinearLayout.VERTICAL; background = bg; clipToOutline = true }
        // strip: drag to move, ⏸ suggestions, ▁ minimise, ✕ close
        val title = TextView(ctx).apply {
            text = stripText(); textSize = 11f; setTextColor(Color.argb(170, 255, 255, 255)); typeface = Typeface.DEFAULT_BOLD; isSingleLine = true
            ellipsize = android.text.TextUtils.TruncateAt.END
            val pv = dp(7f).toInt(); setPadding(dp(12f).toInt(), pv, dp(4f).toInt(), pv)
        }
        fun btn(t: String, click: () -> Unit) = TextView(ctx).apply {
            text = t; textSize = 15f; setTextColor(Color.argb(210, 255, 255, 255)); gravity = Gravity.CENTER
            val ph = dp(11f).toInt(); setPadding(ph, dp(3f).toInt(), ph, dp(3f).toInt())
            setOnClickListener { click() }
        }
        val pause = btn(if (paused) "▶" else "⏸") { setPaused(!paused) }
        val mini = btn("▁") { minimise(!minimised) }
        val close = btn("✕") { autoOpened = false; hide() }
        val strip = LinearLayout(ctx).apply {
            orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL
            setBackgroundColor(Color.argb(40, 255, 255, 255))
            addView(title, LinearLayout.LayoutParams(0, -2, 1f)); addView(pause); addView(mini); addView(close)
        }
        stripTitle = title; pauseBtn = pause
        val wv = WebView(ctx)
        wv.setBackgroundColor(Color.TRANSPARENT)
        wv.settings.javaScriptEnabled = true
        wv.settings.domStorageEnabled = true
        wv.settings.allowFileAccess = false
        wv.settings.allowContentAccess = false
        wv.isLongClickable = false
        wv.setOnLongClickListener { true }          // no text-selection toolbar (needs an activity window)
        wv.isHapticFeedbackEnabled = false
        wv.addJavascriptInterface(Bridge(), "Android")
        wv.webViewClient = object : WebViewClient() {
            override fun shouldInterceptRequest(view: WebView, req: WebResourceRequest): WebResourceResponse? = serve(req.url)
            override fun shouldOverrideUrlLoading(view: WebView, req: WebResourceRequest): Boolean {
                if (req.url.host != HOST) openLink(req.url.toString())
                return req.url.host != HOST
            }
        }
        web = wv
        col.addView(strip, LinearLayout.LayoutParams(-1, -2))
        col.addView(wv, LinearLayout.LayoutParams(-1, 0, 1f))
        fr.addView(col, FrameLayout.LayoutParams(-1, -1))
        // resize grip, bottom-right corner
        val grip = View(ctx).apply {
            background = object : android.graphics.drawable.Drawable() {
                val pt = android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG).apply { color = Color.argb(150, 255, 255, 255); strokeWidth = dp(1.5f) }
                override fun draw(c: android.graphics.Canvas) {
                    val r = bounds; val g = dp(5f)
                    for (i in 1..3) c.drawLine(r.right - g * i - dp(3f), r.bottom - dp(3f), r.right - dp(3f), r.bottom - g * i - dp(3f), pt)
                }
                override fun setAlpha(a: Int) {}
                override fun setColorFilter(f: android.graphics.ColorFilter?) {}
                @Deprecated("Deprecated in Java") override fun getOpacity() = PixelFormat.TRANSLUCENT
            }
        }
        fr.addView(grip, FrameLayout.LayoutParams(dp(30f).toInt(), dp(30f).toInt(), Gravity.BOTTOM or Gravity.END))

        var dx = 0f; var dy = 0f; var x0 = 0; var y0 = 0
        title.setOnTouchListener { _, e ->
            when (e.actionMasked) {
                MotionEvent.ACTION_DOWN -> { dx = e.rawX; dy = e.rawY; x0 = p.x; y0 = p.y; unfocus("drag") }
                MotionEvent.ACTION_MOVE -> {
                    p.x = (x0 + (e.rawX - dx)).toInt().coerceIn(-p.width + dp(80f).toInt(), sw - dp(80f).toInt())
                    p.y = (y0 + (e.rawY - dy)).toInt().coerceIn(0, sh - dp(40f).toInt())
                    relayout()
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> savePos()
            }
            true
        }
        var w0 = 0; var h0 = 0
        grip.setOnTouchListener { _, e ->
            when (e.actionMasked) {
                MotionEvent.ACTION_DOWN -> { dx = e.rawX; dy = e.rawY; w0 = p.width; h0 = p.height }
                MotionEvent.ACTION_MOVE -> {
                    p.width = (w0 + (e.rawX - dx)).toInt().coerceIn(dp(220f).toInt(), sw)
                    if (!minimised) p.height = (h0 + (e.rawY - dy)).toInt().coerceIn(dp(160f).toInt(), sh)
                    relayout()
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> savePos()
            }
            true
        }
        fr.setOnApplyWindowInsetsListener { v, ins ->
            if (Build.VERSION.SDK_INT >= 30) imeHeight(ins.getInsets(WindowInsets.Type.ime()).bottom)
            v.onApplyWindowInsets(ins)
        }
        fr.viewTreeObserver.addOnWindowFocusChangeListener { has ->
            focusLog("window focus $has")
            if (has && focused) { web?.evaluateJavascript("refocus()", null); showIme() }
        }
        try {
            w.addView(fr, p)
            root = fr
            Stealth.watch("assistant", fr, w, p)
        } catch (e: Exception) { CallTranslate.log("assistant window: $e"); root = null; web = null; lp = null; return }
        minimised = false
        wv.loadUrl("https://$HOST/panel.html")
    }

    private var minimised = false
    private var fullH = 0
    private fun minimise(on: Boolean) {
        val p = lp ?: return
        minimised = on
        web?.visibility = if (on) View.GONE else View.VISIBLE
        if (on) { unfocus("minimise"); fullH = p.height; p.height = WindowManager.LayoutParams.WRAP_CONTENT }
        else p.height = if (fullH > 0) fullH else sp().getInt("h", (sh * 0.42f).toInt())
        relayout()
    }

    private fun relayout() { val r = root ?: return; val p = lp ?: return; try { wm?.updateViewLayout(r, p) } catch (_: Exception) {} }
    private fun savePos() {
        val p = lp ?: return
        val e = sp().edit().putInt("x", p.x).putInt("y", if (imeShift) savedY else p.y).putInt("w", p.width)
        if (!minimised && p.height > 0 && !imeShift) e.putInt("h", p.height)
        e.apply()
    }

    private fun stripText() = "⋮⋮  JARVIS · " + (if (live) currentApp.uppercase().take(20) + " · LIVE" else "MEETING ASSISTANT")

    // ---------------- typing (focus) ----------------
    @Volatile var focused = false; private set
    private var imeShift = false; private var savedY = 0; private var savedH = 0
    private val focusLogs = ArrayDeque<String>()
    private fun focusLog(s: String) { synchronized(focusLogs) { focusLogs.addLast(java.text.SimpleDateFormat("HH:mm:ss.SSS", java.util.Locale.US).format(java.util.Date()) + " " + s); while (focusLogs.size > 30) focusLogs.removeFirst() } }
    var lastFocusOk: Boolean? = null; private set
    var lastImeSeen = 0; private set

    private fun focus() {
        val p = lp ?: return; val r = root ?: return
        if (focused) { showIme(); return }
        focused = true
        focusLog("focus: window focusable")
        p.flags = (p.flags and WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE.inv()) or WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL or WindowManager.LayoutParams.FLAG_WATCH_OUTSIDE_TOUCH
        p.softInputMode = WindowManager.LayoutParams.SOFT_INPUT_ADJUST_NOTHING or WindowManager.LayoutParams.SOFT_INPUT_STATE_VISIBLE
        // keep room for the keyboard right away (refined when Android reports the keyboard's height)
        savedY = p.y; savedH = p.height; imeShift = false
        imeHeight((sh * 0.42f).toInt(), guess = true)
        relayout()
        web?.requestFocus()
        main.postDelayed({ if (focused) showIme() }, 120)
        main.postDelayed({
            if (!focused) return@postDelayed
            val has = root?.hasWindowFocus() == true
            lastFocusOk = has
            focusLog("focus check: window focus $has")
            if (!has) typingFallback()
        }, 900)
    }

    private fun showIme() {
        val wv = web ?: return
        wv.requestFocus()
        try { app.getSystemService(InputMethodManager::class.java).showSoftInput(wv, 0) } catch (_: Exception) {}
        if (Build.VERSION.SDK_INT >= 30) try { root?.windowInsetsController?.show(WindowInsets.Type.ime()) } catch (_: Exception) {}
    }

    fun unfocus(why: String) {
        if (!focused) return
        focused = false
        focusLog("unfocus ($why)")
        val p = lp; val r = root
        web?.evaluateJavascript("blurField()", null)
        try { r?.let { app.getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(it.windowToken, 0) } } catch (_: Exception) {}
        if (p != null) {
            p.flags = p.flags or WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE and WindowManager.LayoutParams.FLAG_WATCH_OUTSIDE_TOUCH.inv()
            p.softInputMode = WindowManager.LayoutParams.SOFT_INPUT_ADJUST_NOTHING
            if (imeShift) { p.y = savedY; if (!minimised) p.height = savedH; imeShift = false }
            relayout()
        }
    }

    /** Keyboard height known (or guessed): the panel sits above it while typing. */
    private fun imeHeight(h: Int, guess: Boolean = false) {
        if (!guess) lastImeSeen = h
        val p = lp ?: return
        if (!focused || minimised) return
        if (h <= 0) { if (!guess && imeShift) { p.y = savedY; p.height = savedH; imeShift = false; relayout() }; return }
        val limit = sh - h - dp(4f).toInt()
        val bottom = savedY + savedH
        if (bottom <= limit) { if (imeShift) { p.y = savedY; p.height = savedH; imeShift = false; relayout() }; return }
        imeShift = true
        val top = dp(24f).toInt()
        p.height = minOf(savedH, limit - top).coerceAtLeast(dp(150f).toInt())
        p.y = (limit - p.height).coerceAtLeast(0)
        if (!guess) relayout()
    }

    /** Android didn't give the overlay window focus: a small typing dialog instead. */
    private fun typingFallback() {
        focusLog("fallback: typing dialog")
        val wv = web ?: return
        wv.evaluateJavascript("document.querySelector('#input').value") { v ->
            val draft = if (v == null || v == "null") "" else try { JSONArray("[$v]").optString(0) } catch (_: Exception) { "" }
            unfocus("fallback")
            try {
                app.startActivity(Intent(app, TypeActivity::class.java).putExtra("draft", draft)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION))
            } catch (e: Exception) { focusLog("dialog: $e") }
        }
    }

    /** From the typing dialog. */
    fun typed(text: String, sendIt: Boolean) = main.post {
        if (sendIt && text.isNotBlank()) ask(text.trim(), emptyList(), "") else send(JSONObject().put("type", "draft").put("text", text))
    }

    // ---------------- page <-> app ----------------
    private class Bridge {
        @JavascriptInterface fun post(s: String) { main.post { try { onMsg(JSONObject(s)) } catch (e: Exception) { CallTranslate.log("assistant msg: $e") } } }
    }

    private fun send(o: JSONObject) {
        val s = o.toString()
        if (!pageReady) { if (root != null) queue.add(s); return }
        web?.evaluateJavascript("jv($s)", null)
    }

    private fun onMsg(m: JSONObject) {
        when (m.optString("type")) {
            "ready" -> {
                pageReady = true
                sendLook(); sendMeetings(); sendEntries(); sendStatus(); sendPaused()
                queue.forEach { web?.evaluateJavascript("jv($it)", null) }; queue.clear()
            }
            "focus" -> if (m.optBoolean("on")) focus() else unfocus("page")
            "send" -> { val t = m.optString("text").trim(); unfocus("sent"); if (t.isNotEmpty()) ask(t, emptyList(), "") }
            "readScreen" -> { unfocus("read"); readScreen(m.optString("text")) }
            "cropScreen" -> { unfocus("crop"); cropScreen(m.optString("text")) }
            "copy" -> copy(m.optString("text"))
            "link" -> openLink(m.optString("url"))
            "context" -> { sp().edit().putString("notes", m.optString("text")).apply(); if (viewing == null) current?.context = m.optString("text") }
            "useContext" -> {
                sp().edit().putString("notes", m.optString("text")).apply(); current?.context = m.optString("text")
                send(JSONObject().put("type", "flash").put("text", "Context copied — it's used from now on"))
            }
            "listMeetings" -> sendMeetings()
            "open" -> openMeeting(m.optString("id"))
            "look" -> look(m)
        }
    }

    private fun copy(t: String) {
        try { app.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("Jarvis", t)) } catch (_: Exception) {}
    }

    private fun openLink(u: String) {
        if (!u.startsWith("http")) return
        try { app.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(u)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) } catch (_: Exception) {}
    }

    private fun look(m: JSONObject) {
        val e = sp().edit()
        if (m.has("bg")) e.putString("bg", m.optString("bg").takeIf { Regex("#[0-9a-fA-F]{6}").matches(it) } ?: "#0a0e18")
        if (m.has("font")) e.putInt("font", m.optInt("font", 14).coerceIn(11, 20))
        if (m.has("opacity")) e.putFloat("opacity", m.optDouble("opacity", 0.92).toFloat().coerceIn(0.35f, 1f))
        e.apply()
        if (m.has("stealth")) { Stealth.setMode(m.optString("stealth")); main.postDelayed({ sendLook() }, 400) }
        lp?.let { p -> p.alpha = sp().getFloat("opacity", 0.92f); relayout() }
        if (m.has("bg")) ((root?.getChildAt(0) as? LinearLayout)?.background as? GradientDrawable)?.setColor(Color.parseColor(sp().getString("bg", null) ?: "#0a0e18"))
    }

    private fun sendLook() {
        val st = Stealth.status()
        val note = when {
            Stealth.mode() == "off" -> "Visible in screenshots and screen sharing."
            Stealth.mode() == "secure" -> "Shown as a black box in screenshots and screen sharing."
            st.optBoolean("hidesCaptures") -> "Hidden: left out of screenshots, recordings and screen sharing."
            else -> "Couldn't hide it here: " + st.optString("lastError").ifEmpty { "unknown" } + if (Stealth.mode() == "auto") " (black box instead)" else ""
        }
        send(JSONObject().put("type", "look").put("bg", sp().getString("bg", null) ?: "#0a0e18").put("font", sp().getInt("font", 14))
            .put("opacity", sp().getFloat("opacity", 0.92f).toDouble()).put("stealth", Stealth.mode()).put("stealthNote", note))
    }

    private fun sendMeetings() {
        if (root == null) return
        val list = JSONArray(MeetLog.list().map { JSONObject().put("id", it).put("title", MeetLog.title(it)) })
        send(JSONObject().put("type", "meetings").put("list", list).put("current", current?.id ?: "").put("viewing", viewing ?: current?.id ?: "").put("live", live))
        stripTitle?.text = stripText()
    }

    private fun sendEntries() {
        if (root == null) return
        val v = viewing?.let { MeetLog.open(it) }
        val ro = v != null
        val list = if (ro) v!!.load() else items
        send(JSONObject().put("type", "entries").put("items", JSONArray(list)).put("context", if (ro) v!!.context else notes()).put("readOnly", ro))
    }

    private fun sendStatus() {
        stripTitle?.text = stripText()
        send(JSONObject().put("type", "status").put("text", when {
            viewing != null -> "Saved meeting · read only"
            live -> "Live · suggestions after each line" + if (paused) " · paused" else ""
            current != null -> "Meeting ended · you can still ask about it"
            else -> "No meeting yet · type context for the next one"
        }))
    }

    private fun sendPaused() { pauseBtn?.text = if (paused) "▶" else "⏸"; sendStatus() }

    private fun openMeeting(id: String) {
        viewing = if (id.isEmpty() || id == current?.id) null else id
        sendMeetings(); sendEntries(); sendStatus()
    }

    /** Images of saved meetings + the page itself. */
    private fun serve(u: Uri): WebResourceResponse? {
        if (u.host != HOST) return null
        val path = u.path ?: return null
        return try {
            if (path == "/panel.html") WebResourceResponse("text/html", "utf-8", app.assets.open("meet/panel.html"))
            else {
                val parts = path.trimStart('/').split('/')
                if (parts.size != 2 || parts.any { it.contains("..") }) return WebResourceResponse("text/plain", "utf-8", 404, "Not found", emptyMap(), null)
                val f = File(MeetLog.root(), parts[0] + "/" + parts[1])
                if (!f.isFile) return WebResourceResponse("text/plain", "utf-8", 404, "Not found", emptyMap(), null)
                WebResourceResponse(if (f.name.endsWith(".png")) "image/png" else "image/jpeg", null, f.inputStream())
            }
        } catch (_: Exception) { null }
    }

    // ---------------- asking the AI ----------------
    /** Free models through the Jarvis server (FreeLLM first; pictures go to a vision model there). */
    fun ask(text: String, images: List<ByteArray>, what: String) {
        if (viewing != null) { viewing = null; sendMeetings(); sendEntries() }
        val s = ensureSession()
        val urls = images.map { s.saveImage(it, "jpg") }
        val shownQ = text.ifEmpty { when (what) { "screen" -> "📷 Read my screen"; "crop" -> "✂ This part of my screen"; else -> "" } }
        val hist = ArrayList<Pair<String, String>>()
        var q: String? = null
        for (o in items) when (o.optString("kind")) {
            "user" -> q = o.optString("text")
            "ai" -> if (q != null && !o.optBoolean("pending")) { hist.add(q to o.optString("text")); q = null }
        }
        put(item("user", shownQ).put("images", JSONArray(urls)))
        val ai = item("ai", "").put("pending", true)
        put(ai, false)
        val body = JSONObject().put("question", text).put("notes", notes()).put("captions", JSONArray(captions.takeLast(60)))
            .put("history", JSONArray(hist.takeLast(6).map { JSONArray(listOf(it.first, it.second)) }))
            .put("images", JSONArray(images.map { android.util.Base64.encodeToString(it, android.util.Base64.NO_WRAP) }))
            .put("screen", what)
        val t0 = System.currentTimeMillis()
        val cookie = try { android.webkit.CookieManager.getInstance().getCookie(Device.BASE) } catch (_: Exception) { null }
        thread(name = "assistant-ask", isDaemon = true) {
            var answer = ""; var engine = ""
            try {
                val r = postJson("api/meeting/chat", body, if (images.isEmpty()) 30_000 else 45_000, cookie)
                answer = r.optString("answer"); engine = r.optString("engine")
            } catch (e: Exception) { answer = "Couldn't reach the AI (${e.javaClass.simpleName})." }
            val sec = "%.1f s".format((System.currentTimeMillis() - t0) / 1000.0)
            main.post {
                ai.put("pending", false).put("text", answer.ifEmpty { "No answer from the AI — try again." })
                    .put("engine", listOf(engine.ifEmpty { "AI" }, sec).joinToString(" · ")).put("t", System.currentTimeMillis())
                lastAsk = JSONObject().put("ms", System.currentTimeMillis() - t0).put("engine", engine).put("chars", answer.length).put("images", images.size)
                put(ai)
            }
        }
    }
    var lastAsk: JSONObject? = null; private set

    fun postJson(path: String, body: JSONObject, readMs: Int, cookie: String?): JSONObject {
        if (cookie == null) throw IllegalStateException("not signed in")
        val c = (java.net.URL(Device.BASE + path).openConnection() as java.net.HttpURLConnection).apply {
            requestMethod = "POST"; doOutput = true; connectTimeout = 4000; readTimeout = readMs
            setRequestProperty("Cookie", cookie); setRequestProperty("Content-Type", "application/json")
            setRequestProperty("User-Agent", Device.userAgent(app))
        }
        c.outputStream.use { it.write(body.toString().toByteArray()) }
        if (c.responseCode !in 200..299) throw java.io.IOException("HTTP ${c.responseCode}")
        return JSONObject(c.inputStream.bufferedReader().readText())
    }

    private fun readScreen(text: String) {
        send(JSONObject().put("type", "flash").put("text", "Reading the screen…"))
        Shot.take({ bmp, how ->
            lastShot = how
            if (bmp == null) { send(JSONObject().put("type", "flash").put("text", "Couldn't read the screen: $how")); return@take }
            val jpg = Shot.jpeg(bmp); bmp.recycle()
            ask(text, listOf(jpg), "screen")
        })
    }
    var lastShot = ""; private set

    private fun cropScreen(text: String) {
        CropOverlay.start(app) { r ->
            if (r == null) { send(JSONObject().put("type", "flash").put("text", "Area cancelled")); return@start }
            Shot.take({ bmp, how ->
                lastShot = how
                if (bmp == null) { send(JSONObject().put("type", "flash").put("text", "Couldn't read the screen: $how")); return@take }
                val c = Rect(r); c.intersect(0, 0, bmp.width, bmp.height)
                if (c.width() < 8 || c.height() < 8) { bmp.recycle(); return@take }
                val part = Bitmap.createBitmap(bmp, c.left, c.top, c.width(), c.height()); bmp.recycle()
                val jpg = Shot.jpeg(part); part.recycle()
                ask(text, listOf(jpg), "crop")
            })
        }
    }

    // ---------------- remote checks ----------------
    fun demo() = main.post {
        if (current == null) begin("Demo", false)
        main.postDelayed({
            caption(-1, "Can we move the delivery to next Friday?", "Können wir die Lieferung auf nächsten Freitag verschieben?")
            val id = suggestBegin()
            suggestSet(id, listOf("Ja, Freitag passt mir gut." to "Yes, Friday works well for me.", "Welche Uhrzeit wäre Ihnen recht?" to "What time would suit you?"), "demo", true)
            put(item("user", "What should I watch out for?"))
            put(item("ai", "**Confirm the date in writing** and ask whether the *price* stays the same.\n\n- Friday 28 Nov\n- same price").put("engine", "demo"))
        }, 300)
    }

    fun status(): JSONObject = JSONObject().put("showing", root != null).put("pageReady", pageReady).put("a11yWindow", a11y)
        .put("live", live).put("app", currentApp).put("meeting", current?.id ?: "").put("viewing", viewing ?: "").put("items", items.size)
        .put("paused", paused).put("minimised", minimised).put("focused", focused).put("lastFocusOk", lastFocusOk ?: JSONObject.NULL)
        .put("hasWindowFocus", root?.hasWindowFocus() ?: false).put("imeHeightSeen", lastImeSeen)
        .put("window", lp?.let { JSONArray(listOf(it.x, it.y, it.width, it.height)) } ?: JSONObject.NULL)
        .put("opacity", sp().getFloat("opacity", 0.92f).toDouble()).put("notes", notes().length).put("lastShot", lastShot)
        .put("lastAsk", lastAsk ?: JSONObject.NULL).put("meetings", MeetLog.list().size)
        .put("focusLog", JSONArray(synchronized(focusLogs) { focusLogs.toList() })).put("stealth", Stealth.status())

    /** Remote test of the typing path: focus the input as if it was touched; result after `ms`. */
    fun focusTest(ms: Long, done: (JSONObject) -> Unit) = main.post {
        if (root == null) { done(JSONObject().put("error", "panel not shown")); return@post }
        web?.evaluateJavascript("jv({type:'focusInput'})", null)
        main.postDelayed({
            val r = status()
            web?.evaluateJavascript("(function(){var a=document.activeElement;return (a?a.id:'')+'|'+document.hasFocus()})()") { v ->
                r.put("activeElement", v)
                done(r)
                main.postDelayed({ unfocus("test") }, 300)
            }
        }, ms)
    }
}
