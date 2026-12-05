package org.selfhosted.jarvis

import android.content.Context
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.view.SurfaceControl
import android.view.View
import android.view.ViewTreeObserver
import android.view.WindowManager
import org.json.JSONArray
import org.json.JSONObject
import java.lang.ref.WeakReference

/**
 * Keeps Jarvis' floating boxes (orb + captions, meeting assistant, crop overlay) out of screenshots, screen
 * recordings and screen sharing (owner 2026-11-21: "undetected for the phone too").
 *
 *  - "skip": SurfaceFlinger's skip-screenshot layer flag on each box's window surface (the flag Android uses for
 *    its own screen decorations). Such a layer is drawn only on the phone's own display: it is left out of
 *    screenshots (screencap, the screenshot button, AccessibilityService.takeScreenshot) and out of every virtual
 *    display, which is what screen recording and screen sharing (MediaProjection) use. Nothing is left in its place.
 *    It's a hidden platform call (SurfaceControl.Transaction#setSkipScreenshot), reached via HiddenApiBypass.
 *  - "secure": FLAG_SECURE: the box shows as a black rectangle in captures (content hidden, but a box is visible).
 *  - "auto" (default): skip; a window where skip fails falls back to secure.
 *  - "off".
 * The flag belongs to the surface; Android may give a window a new surface (after hide/show), so it is re-applied
 * whenever the surface changes (checked before each draw).
 */
object Stealth {
    private val main = Handler(Looper.getMainLooper())
    private var app: Context? = null
    fun init(ctx: Context) { if (app == null) app = ctx.applicationContext }

    fun mode(): String = app?.getSharedPreferences("meetpanel", 0)?.getString("stealth", "auto") ?: "auto"
    fun setMode(m: String) {
        val v = m.takeIf { it in listOf("auto", "skip", "secure", "off") } ?: "auto"
        app?.getSharedPreferences("meetpanel", 0)?.edit()?.putString("stealth", v)?.apply()
        main.post { reapplyAll() }
    }

    @Volatile private var bypassDone = false
    @Volatile var lastError = ""; private set
    @Volatile var skipOk = 0; private set
    @Volatile var skipFailed = 0; private set

    private class Win(val name: String, view: View, val wm: WindowManager, val lp: WindowManager.LayoutParams) {
        val ref = WeakReference(view)
        var native = 0L
        var at = 0L
        var state = "new"      // skip | secure | off | failed: <why>
        var listener: ViewTreeObserver.OnPreDrawListener? = null
    }
    private val wins = ArrayList<Win>()

    /** Call before wm.addView: FLAG_SECURE for "secure" mode. */
    fun prepare(lp: WindowManager.LayoutParams) {
        if (mode() == "secure") lp.flags = lp.flags or WindowManager.LayoutParams.FLAG_SECURE
        else lp.flags = lp.flags and WindowManager.LayoutParams.FLAG_SECURE.inv()
    }

    /** Call right after wm.addView(view, lp). */
    fun watch(name: String, view: View, wm: WindowManager, lp: WindowManager.LayoutParams) {
        init(view.context)
        wins.removeAll { it.ref.get() == null || it.ref.get() === view }
        val w = Win(name, view, wm, lp)
        wins.add(w)
        val l = ViewTreeObserver.OnPreDrawListener { try { check(w) } catch (_: Throwable) {}; true }
        w.listener = l
        view.viewTreeObserver.addOnPreDrawListener(l)
        view.post { try { check(w) } catch (_: Throwable) {} }
    }

    fun forget(view: View) {
        val it = wins.iterator()
        while (it.hasNext()) { val w = it.next(); val v = w.ref.get(); if (v == null || v === view) { try { w.listener?.let { l -> v?.viewTreeObserver?.removeOnPreDrawListener(l) } } catch (_: Exception) {}; it.remove() } }
    }

    /** True when every Jarvis box is left out of captures (no need to hide them before Read screen). */
    fun hidesCaptures(): Boolean = wins.toList().filter { it.ref.get()?.isAttachedToWindow == true }.let { l -> l.isNotEmpty() && l.all { it.state == "skip" } }

    private fun reapplyAll() { wins.toList().forEach { w -> w.native = 0L; w.state = "new"; check(w) } }

    private fun check(w: Win) {
        val v = w.ref.get() ?: return
        if (!v.isAttachedToWindow) return
        val m = mode()
        val wantSecure = m == "secure"
        if (m == "off" || m == "secure") {
            setSecure(w, v, wantSecure)
            if (w.native != 0L) { setSkip(v, false); w.native = 0L }
            w.state = m
            return
        }
        val sc = surface(v) ?: run { if (w.state == "new") failed(w, v, m, lastError.ifEmpty { "no surface" }); return }
        val nat = nativeOf(sc)
        if (nat != 0L && nat == w.native) return       // same surface, flag already on
        val now = android.os.SystemClock.uptimeMillis()
        if (nat == 0L && w.state == "skip" && now - w.at < 1000) return   // can't tell surfaces apart: re-apply once a second
        w.at = now
        if (setSkip(v, true, sc)) {
            w.native = if (nat != 0L) nat else -1L
            if (w.state != "skip") { skipOk++; CallTranslate.log("stealth: ${w.name} hidden from captures (skip-screenshot)") }
            w.state = "skip"
            setSecure(w, v, false)
        } else failed(w, v, m, lastError)
    }

    private fun failed(w: Win, v: View, m: String, why: String) {
        if (w.state.startsWith("failed") || w.state == "secure-fallback") return
        skipFailed++
        CallTranslate.log("stealth: ${w.name}: skip-screenshot failed ($why)" + if (m == "auto") " -> FLAG_SECURE" else "")
        if (m == "auto") { setSecure(w, v, true); w.state = "secure-fallback" } else w.state = "failed: $why"
        w.native = -2L
    }

    private fun setSecure(w: Win, v: View, on: Boolean) {
        val has = w.lp.flags and WindowManager.LayoutParams.FLAG_SECURE != 0
        if (has == on) return
        w.lp.flags = if (on) w.lp.flags or WindowManager.LayoutParams.FLAG_SECURE else w.lp.flags and WindowManager.LayoutParams.FLAG_SECURE.inv()
        try { w.wm.updateViewLayout(v, w.lp) } catch (_: Exception) {}
    }

    private fun bypass() {
        if (bypassDone) return
        bypassDone = true
        if (Build.VERSION.SDK_INT >= 28) try {
            org.lsposed.hiddenapibypass.HiddenApiBypass.addHiddenApiExemptions("Landroid/view/ViewRootImpl;", "Landroid/view/SurfaceControl")
        } catch (t: Throwable) { lastError = "bypass: ${t.javaClass.simpleName}" }
    }

    private var getSc: java.lang.reflect.Method? = null
    private val nativeField by lazy { try { SurfaceControl::class.java.getDeclaredField("mNativeObject").apply { isAccessible = true } } catch (_: Throwable) { null } }

    /** The window's own surface (ViewRootImpl#getSurfaceControl, hidden). */
    private fun surface(v: View): SurfaceControl? {
        if (Build.VERSION.SDK_INT < 31) { lastError = "Android < 12"; return null }
        bypass()
        return try {
            val root: Any = (if (Build.VERSION.SDK_INT >= 33) v.rootSurfaceControl else null)
                ?: View::class.java.getDeclaredMethod("getViewRootImpl").apply { isAccessible = true }.invoke(v) ?: return null
            val m = getSc ?: root.javaClass.getDeclaredMethod("getSurfaceControl").apply { isAccessible = true }.also { getSc = it }
            val sc = m.invoke(root) as? SurfaceControl
            if (sc == null || !sc.isValid) { lastError = "surface not ready"; null } else sc
        } catch (t: Throwable) { lastError = "surface: " + cause(t); null }
    }

    private fun nativeOf(sc: SurfaceControl): Long = try { nativeField?.getLong(sc) ?: 0L } catch (_: Throwable) { 0L }

    private fun setSkip(v: View, on: Boolean, given: SurfaceControl? = null): Boolean {
        val sc = given ?: surface(v) ?: return false
        return try {
            val t = SurfaceControl.Transaction()
            SurfaceControl.Transaction::class.java.getDeclaredMethod("setSkipScreenshot", SurfaceControl::class.java, Boolean::class.javaPrimitiveType)
                .apply { isAccessible = true }.invoke(t, sc, on)
            t.apply()
            true
        } catch (t: Throwable) { lastError = "setSkipScreenshot: " + cause(t); false }
    }

    private fun cause(t: Throwable): String {
        var e = t
        while (e is java.lang.reflect.InvocationTargetException && e.cause != null) e = e.cause!!
        return e.javaClass.simpleName + (e.message?.let { ": " + it.take(120) } ?: "")
    }

    // ---------------- hide everything for a moment (Read screen without skip-screenshot) ----------------
    fun hideAll(hide: Boolean) {
        wins.forEach { w -> w.ref.get()?.let { it.visibility = if (hide) View.INVISIBLE else View.VISIBLE } }
    }

    fun status(): JSONObject = JSONObject().put("mode", mode()).put("sdk", Build.VERSION.SDK_INT).put("lastError", lastError)
        .put("skipOk", skipOk).put("skipFailed", skipFailed).put("hidesCaptures", hidesCaptures())
        .put("windows", JSONArray(wins.filter { it.ref.get() != null }.map { w ->
            val v = w.ref.get()!!
            val loc = IntArray(2); try { v.getLocationOnScreen(loc) } catch (_: Exception) {}
            JSONObject().put("name", w.name).put("state", w.state).put("attached", v.isAttachedToWindow)
                .put("secureFlag", w.lp.flags and WindowManager.LayoutParams.FLAG_SECURE != 0).put("type", w.lp.type)
                .put("rect", JSONArray(listOf(loc[0], loc[1], v.width, v.height)))
        }))

    /** Screen rectangles of the shown boxes (for the capture check). */
    fun rects(): List<Pair<String, IntArray>> = wins.mapNotNull { w ->
        val v = w.ref.get()?.takeIf { it.isAttachedToWindow && it.visibility == View.VISIBLE && it.width > 0 } ?: return@mapNotNull null
        val loc = IntArray(2); v.getLocationOnScreen(loc)
        w.name to intArrayOf(loc[0], loc[1], v.width, v.height)
    }
}
