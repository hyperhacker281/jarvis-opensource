package org.selfhosted.jarvis

import android.accessibilityservice.AccessibilityService
import android.content.ComponentName
import android.content.Context
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.provider.Settings
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo

/**
 * Presses WhatsApp's Send button for a message Jarvis just opened (only while [arm]ed, for ~10 s, and only inside
 * WhatsApp), then leaves WhatsApp. It never reads or touches anything else. Turned on once in
 * Settings > Accessibility > Installed apps > Jarvis (sideloaded apps first need "Allow restricted settings" in App info).
 */
class WaSender : AccessibilityService() {
    companion object {
        private val main = Handler(Looper.getMainLooper())
        @Volatile private var text: String? = null
        @Volatile private var armedAt = 0L
        @Volatile private var sent = false
        @Volatile private var instance: WaSender? = null

        fun ready(ctx: Context): Boolean {
            val on = Settings.Secure.getString(ctx.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES) ?: return false
            return on.contains(ComponentName(ctx, WaSender::class.java).flattenToString()) && instance != null
        }

        fun arm(t: String) { text = t; sent = false; armedAt = SystemClock.elapsedRealtime() }

        /** Calls back (on the main thread) once Send was pressed, or false after [ms]. */
        fun await(ms: Long, cb: (Boolean) -> Unit) {
            val until = SystemClock.elapsedRealtime() + ms
            fun check() {
                when {
                    sent -> cb(true)
                    SystemClock.elapsedRealtime() > until -> { text = null; cb(false) }
                    else -> { instance?.tryNow(); main.postDelayed(::check, 250) }
                }
            }
            main.postDelayed(::check, 400)
        }
    }

    override fun onServiceConnected() { instance = this }
    override fun onUnbind(intent: android.content.Intent?): Boolean { instance = null; return super.onUnbind(intent) }
    override fun onInterrupt() {}

    override fun onAccessibilityEvent(e: AccessibilityEvent?) {
        if (e?.packageName?.toString()?.startsWith("com.whatsapp") == true) tryNow()
    }

    private fun tryNow() {
        val t = text ?: return
        if (SystemClock.elapsedRealtime() - armedAt > 10_000) { text = null; return }
        val root = rootInActiveWindow ?: return
        if (root.packageName?.toString()?.startsWith("com.whatsapp") != true) return
        // the message must be the one Jarvis typed (never press Send on something else)
        val entry = root.findAccessibilityNodeInfosByViewId("${root.packageName}:id/entry").firstOrNull()
        if (entry != null && entry.text?.toString()?.trim() != t.trim()) return
        val send = root.findAccessibilityNodeInfosByViewId("${root.packageName}:id/send").firstOrNull()
            ?: find(root) { n -> n.isClickable && n.contentDescription?.toString().equals("Send", true) }
            ?: return
        if (send.performAction(AccessibilityNodeInfo.ACTION_CLICK)) {
            text = null; sent = true
            // leave WhatsApp: back to where the phone was
            main.postDelayed({ performGlobalAction(GLOBAL_ACTION_BACK) }, 600)
            main.postDelayed({ performGlobalAction(GLOBAL_ACTION_HOME) }, 1100)
        }
    }

    private fun find(n: AccessibilityNodeInfo, ok: (AccessibilityNodeInfo) -> Boolean): AccessibilityNodeInfo? {
        if (ok(n)) return n
        for (i in 0 until n.childCount) n.getChild(i)?.let { c -> find(c, ok)?.let { return it } }
        return null
    }
}
