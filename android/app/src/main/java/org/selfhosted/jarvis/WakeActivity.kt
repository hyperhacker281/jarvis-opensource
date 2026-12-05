package org.selfhosted.jarvis

import android.app.Activity
import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Typeface
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.Gravity
import android.view.View
import android.view.WindowManager
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView

/**
 * What "Hey Jarvis" shows on a locked phone: turns the screen on over the lock screen (no unlock) and mirrors the
 * hands-free conversation (Headless) — a pulsing reactor, what was heard and what Jarvis answers. Closes itself
 * a few seconds after the conversation ends; "Open Jarvis" asks to unlock and opens the full app.
 */
class WakeActivity : Activity() {
    companion object {
        @Volatile private var current: WakeActivity? = null
        /** True while the panel is on screen: Jarvis is in the foreground, so it may open Encore over the lock screen. */
        @Volatile var visible = false
        private val main = Handler(Looper.getMainLooper())
        private var state = "listening"; private var heard = ""; private var said = ""
        /** The whole conversation since "Hey Jarvis": (true = you, false = Jarvis) and the words being heard right now. */
        private val lines = mutableListOf<Pair<Boolean, String>>()
        private var live = ""

        fun open(ctx: Context) {
            state = "listening"; heard = ""; said = ""; lines.clear(); live = ""
            ctx.startActivity(Intent(ctx, WakeActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION))
        }

        /** Called by Headless on the main thread. state: listening, thinking, speaking, done. */
        fun show(st: String, h: String? = null, s: String? = null) {
            if (st == "listening") live = ""
            if (st == "speaking") {               // a finished turn: what you said and what Jarvis answered
                (h ?: live).takeIf { it.isNotBlank() }?.let { lines.add(true to it) }
                s?.takeIf { it.isNotBlank() }?.let { lines.add(false to it) }
                live = ""
            }
            state = st; h?.let { heard = it }; s?.let { said = it }
            main.post { current?.render() }
            Bubble.update(st, h, s)
        }

        /** Live captions: what Whisper has heard so far while you are still speaking. */
        fun partial(text: String) { live = text; main.post { current?.render() }; Bubble.partial(text) }
    }

    private lateinit var orb: Orb
    private lateinit var stateView: TextView
    private lateinit var heardView: TextView
    private lateinit var sayView: TextView
    private lateinit var scroll: android.widget.ScrollView
    private var touchedAt = 0L
    private val closer = Runnable { finish() }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= 27) { setShowWhenLocked(true); setTurnScreenOn(true) }
        @Suppress("DEPRECATION")
        window.addFlags(WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED or WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON or
            WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        val d = resources.displayMetrics.density
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL; gravity = Gravity.CENTER
            setBackgroundColor(Color.rgb(4, 7, 13)); setPadding((24 * d).toInt(), (48 * d).toInt(), (24 * d).toInt(), (32 * d).toInt())
        }
        fun text(size: Float, color: Int) = TextView(this).apply {
            textSize = size; setTextColor(color); gravity = Gravity.CENTER; setPadding(0, (8 * d).toInt(), 0, (8 * d).toInt())
        }
        root.addView(text(15f, Color.rgb(70, 216, 255)).apply { text = "J A R V I S"; typeface = Typeface.DEFAULT_BOLD })
        orb = Orb(this)
        root.addView(orb, LinearLayout.LayoutParams((180 * d).toInt(), (180 * d).toInt()).apply { topMargin = (16 * d).toInt(); bottomMargin = (8 * d).toInt() })
        stateView = text(13f, Color.rgb(127, 152, 173)); root.addView(stateView)
        // the conversation: takes only the space left, scrolls, follows the newest words
        heardView = text(18f, Color.rgb(207, 233, 255)).apply { gravity = Gravity.START; setLineSpacing(0f, 1.15f) }
        scroll = android.widget.ScrollView(this).apply {
            isVerticalFadingEdgeEnabled = true; setFadingEdgeLength((24 * d).toInt()); isFillViewport = false
            addView(heardView)
            setOnTouchListener { _, _ -> touchedAt = android.os.SystemClock.elapsedRealtime(); false }
        }
        root.addView(scroll, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, 0, 1f))
        sayView = text(1f, Color.TRANSPARENT).apply { visibility = View.GONE }
        root.addView(Button(this).apply {
            text = "Open Jarvis"; setTextColor(Color.rgb(70, 216, 255)); setBackgroundColor(Color.TRANSPARENT)
            setOnClickListener { openApp() }
        }, LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = (28 * d).toInt() })
        setContentView(root)
        current = this
        render()
    }

    override fun onStart() { super.onStart(); visible = true }
    override fun onStop() { visible = false; super.onStop() }

    override fun onDestroy() {
        if (current === this) current = null
        main.removeCallbacks(closer)
        super.onDestroy()
    }

    private fun render() {
        stateView.text = when (state) { "listening" -> "LISTENING"; "thinking" -> "THINKING"; "speaking" -> ""; else -> "" }
        val sb = android.text.SpannableStringBuilder()
        fun add(t: String, color: Int, italic: Boolean = false) {
            if (sb.isNotEmpty()) sb.append("\n\n")
            val st = sb.length; sb.append(t)
            sb.setSpan(android.text.style.ForegroundColorSpan(color), st, sb.length, 0)
            if (italic) sb.setSpan(android.text.style.StyleSpan(Typeface.ITALIC), st, sb.length, 0)
        }
        for ((you, t) in lines) add(t, if (you) Color.rgb(207, 233, 255) else Color.rgb(70, 216, 255))
        if (live.isNotBlank()) add("$live …", Color.rgb(150, 175, 195), italic = true)
        heardView.text = sb
        // follow the newest words, unless you scrolled back in the last 4 s
        if (android.os.SystemClock.elapsedRealtime() - touchedAt > 4000) scroll.post { scroll.fullScroll(View.FOCUS_DOWN) }
        orb.mode = state
        main.removeCallbacks(closer)
        if (state == "done") main.postDelayed(closer, 6000)
    }

    private fun openApp() {
        val go = { startActivity(Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)); finish() }
        val km = getSystemService(KeyguardManager::class.java)
        if (Build.VERSION.SDK_INT >= 26 && km.isKeyguardLocked) {
            km.requestDismissKeyguard(this, object : KeyguardManager.KeyguardDismissCallback() {
                override fun onDismissSucceeded() { go() }
            })
        } else go()
    }

    /** A small arc-reactor: rings that pulse while listening, spin while thinking. */
    private class Orb(ctx: Context) : View(ctx) {
        var mode = "listening"
        private val p = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE }
        private var t = 0f
        override fun onDraw(c: Canvas) {
            val cx = width / 2f; val cy = height / 2f; val r = minOf(cx, cy) * 0.8f
            t += 0.05f
            val pulse = when (mode) { "listening" -> 0.08f * (1 + Math.sin(t * 3.0).toFloat()); "speaking" -> 0.05f * (1 + Math.sin(t * 6.0).toFloat()); else -> 0f }
            for (i in 0 until 3) {
                p.color = Color.argb(200 - i * 50, 70, 216, 255); p.strokeWidth = 6f - i * 1.5f
                c.drawCircle(cx, cy, r * (0.45f + i * 0.22f) * (1 + pulse), p)
            }
            if (mode == "thinking") {
                p.strokeWidth = 8f; p.color = Color.rgb(70, 216, 255)
                c.drawArc(cx - r, cy - r, cx + r, cy + r, (t * 180) % 360, 90f, false, p)
            }
            p.style = Paint.Style.FILL; p.color = Color.argb(230, 120, 230, 255)
            c.drawCircle(cx, cy, r * 0.22f * (1 + pulse), p); p.style = Paint.Style.STROKE
            if (mode != "done") postInvalidateOnAnimation()
        }
    }
}
