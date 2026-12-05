package org.selfhosted.jarvis

import android.accessibilityservice.AccessibilityService
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.os.SystemClock
import android.provider.Settings
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import android.view.accessibility.AccessibilityWindowInfo
import org.json.JSONObject

/** Reads the page in front (browser or job app) when you ask "create a resume for this job": address bar, title, visible text.
 *  Only on request, plus a light snapshot of browsers and job apps so the page is known even after you switch to Jarvis. */
class ScreenReader : AccessibilityService() {
    companion object {
        @Volatile var instance: ScreenReader? = null
        @Volatile private var last: JSONObject? = null
        private val URL_IDS = listOf("url_bar", "location_bar_edit_text", "mozac_browser_toolbar_url_view", "url_field", "search_box_text", "url")
        private val WATCH = Regex("chrome|browser|firefox|mozilla|emmx|opera|brave|duckduckgo|sbrowser|vivaldi|linkedin|indeed|xing|stepstone|glassdoor")

        fun enabled(ctx: Context): Boolean {
            val on = Settings.Secure.getString(ctx.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES) ?: ""
            return on.contains(ComponentName(ctx, ScreenReader::class.java).flattenToString()) && instance != null
        }

        fun context(): JSONObject? = instance?.read() ?: last

        /** The page plus a screenshot (Android 11+), so the AI can see which job is open even when the text is a long list. */
        fun contextWithShot(done: (JSONObject?) -> Unit) {
            val s = instance ?: return done(last)
            val d = s.read() ?: last
            if (d == null || android.os.Build.VERSION.SDK_INT < 30) return done(d)
            try {
                s.takeScreenshot(android.view.Display.DEFAULT_DISPLAY, s.mainExecutor, object : android.accessibilityservice.AccessibilityService.TakeScreenshotCallback {
                    override fun onSuccess(r: android.accessibilityservice.AccessibilityService.ScreenshotResult) {
                        try {
                            val hw = android.graphics.Bitmap.wrapHardwareBuffer(r.hardwareBuffer, r.colorSpace)
                            r.hardwareBuffer.close()
                            if (hw != null) {
                                val sw = hw.copy(android.graphics.Bitmap.Config.ARGB_8888, false); hw.recycle()
                                val w = 720; val h = (sw.height * w / sw.width.toFloat()).toInt()
                                val small = android.graphics.Bitmap.createScaledBitmap(sw, w, h, true); sw.recycle()
                                val out = java.io.ByteArrayOutputStream()
                                small.compress(android.graphics.Bitmap.CompressFormat.JPEG, 70, out); small.recycle()
                                d.put("screenshot", android.util.Base64.encodeToString(out.toByteArray(), android.util.Base64.NO_WRAP))
                            }
                        } catch (_: Exception) {}
                        done(d)
                    }
                    override fun onFailure(code: Int) { done(d) }
                })
            } catch (_: Exception) { done(d) }
        }
    }

    private var lastAt = 0L

    override fun onServiceConnected() { instance = this; Bubble.refresh(this) }
    override fun onUnbind(intent: Intent?): Boolean { instance = null; return super.onUnbind(intent) }
    override fun onInterrupt() {}

    override fun onAccessibilityEvent(e: AccessibilityEvent?) {
        val p = e?.packageName?.toString() ?: return
        if (!WATCH.containsMatchIn(p)) return
        val now = SystemClock.elapsedRealtime()
        if (now - lastAt < 4000) return
        lastAt = now
        try { rootInActiveWindow?.takeIf { it.packageName?.toString() == p }?.let { r -> snapshot(r)?.let { last = it } } } catch (_: Exception) {}
    }

    private fun read(): JSONObject? {
        val roots = mutableListOf<AccessibilityNodeInfo>()
        try { rootInActiveWindow?.let { roots.add(it) } } catch (_: Exception) {}
        try { windows.filter { it.type == AccessibilityWindowInfo.TYPE_APPLICATION }.mapNotNull { it.root }.forEach { roots.add(it) } } catch (_: Exception) {}
        val r = roots.firstOrNull { val p = it.packageName?.toString() ?: ""; p != packageName && !p.startsWith("com.android.systemui") && !p.contains("launcher") }
            ?: return null
        return snapshot(r)?.also { if (WATCH.containsMatchIn(it.optString("app"))) last = it }
    }

    private fun snapshot(root: AccessibilityNodeInfo): JSONObject? {
        val seen = LinkedHashSet<String>()
        val vis = LinkedHashSet<String>()      // only what is on screen right now (the opened job, not the list behind it)
        var url = ""; var title = ""; var n = 0; var chars = 0
        val stack = ArrayDeque<AccessibilityNodeInfo>().apply { add(root) }
        while (stack.isNotEmpty() && n < 2500 && chars < 14000) {
            val v = stack.removeLast(); n++
            val id = v.viewIdResourceName?.substringAfter(":id/") ?: ""
            val t = (v.text ?: v.contentDescription)?.toString()?.trim().orEmpty()
            if (url.isEmpty() && id in URL_IDS && t.isNotEmpty()) url = t
            else if (title.isEmpty() && v.className?.toString() == "android.webkit.WebView" && t.isNotEmpty()) title = t
            else if (t.length > 1 && seen.add(t)) chars += t.length
            if (t.length > 1 && v.isVisibleToUser && vis.size < 400) vis.add(t)
            for (i in v.childCount - 1 downTo 0) v.getChild(i)?.let { stack.add(it) }
        }
        if (seen.isEmpty() && url.isEmpty()) return null
        return JSONObject().put("app", root.packageName?.toString() ?: "").put("url", url).put("title", title)
            .put("text", seen.joinToString("\n").take(14000)).put("visible", vis.joinToString("\n").take(6000))
    }
}
