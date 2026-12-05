package org.selfhosted.jarvis

import android.content.Context
import java.util.UUID

object Prefs {
    private fun sp(ctx: Context) = ctx.getSharedPreferences("jarvis", Context.MODE_PRIVATE)

    /** Stable id for this phone; the page reports it (from `info`) and the background link uses it. */
    fun deviceId(ctx: Context): String {
        val p = sp(ctx)
        p.getString("device_id", null)?.let { return it }
        val id = "android-" + UUID.randomUUID().toString().replace("-", "").take(16)
        p.edit().putString("device_id", id).apply()
        return id
    }

    /** Optional "Hey Jarvis" listening in the background (off by default). */
    fun wake(ctx: Context) = sp(ctx).getBoolean("wake", false)
    fun setWake(ctx: Context, on: Boolean) = sp(ctx).edit().putBoolean("wake", on).apply()
    /** "Hey Jarvis" score needed to wake (openWakeWord's default is 0.5; the owner's voice on this phone peaked at 0.45). */
    @Volatile private var thr = -1f
    // low on purpose: plain "Jarvis" scores lower than "Hey Jarvis", and Whisper confirms every wake (LinkService.confirmWake)
    fun wakeThreshold(ctx: Context): Float { if (thr < 0) thr = sp(ctx).getFloat("wake_threshold2", 0.2f); return thr }
    fun setWakeThreshold(ctx: Context, v: Float) { thr = v.coerceIn(0.1f, 0.9f); sp(ctx).edit().putFloat("wake_threshold2", thr).apply() }

    /** Background link to the brain (on by default). */
    fun link(ctx: Context) = sp(ctx).getBoolean("link", true)

    /** Last language the page asked for, reused by the wake-word listener. */
    fun lang(ctx: Context) = sp(ctx).getString("lang", "en-IN") ?: "en-IN"
    fun setLang(ctx: Context, lang: String) = sp(ctx).edit().putString("lang", lang).apply()

    /** One-time prompts. */
    fun once(ctx: Context, key: String): Boolean {
        val p = sp(ctx)
        if (p.getBoolean("once_$key", false)) return false
        p.edit().putBoolean("once_$key", true).apply()
        return true
    }
}
