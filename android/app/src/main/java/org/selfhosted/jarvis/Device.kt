package org.selfhosted.jarvis

import android.content.Context
import android.os.Build
import android.provider.Settings
import org.json.JSONArray
import org.json.JSONObject

object Device {
    val BASE = BuildConfig.JARVIS_URL.trimEnd('/') + "/"
    val HOST = android.net.Uri.parse(BASE).host.orEmpty()

    /** What the page can ask for over window.JarvisNative. */
    val PAGE_CAPS = listOf("info", "listen.start", "listen.stop", "listen.record", "wake.get", "wake.set", "wake.status", "speaking") + Actions.DEVICE
    /** What the brain can ask for over the background link. */
    val LINK_CAPS = listOf("info", "wake.status", "wake.tune", "say") + Actions.DEVICE

    fun name(ctx: Context): String =
        try { Settings.Global.getString(ctx.contentResolver, Settings.Global.DEVICE_NAME) } catch (_: Exception) { null }
            ?.takeIf { it.isNotBlank() } ?: Build.MODEL

    @Suppress("DEPRECATION")
    fun version(ctx: Context): String =
        try { ctx.packageManager.getPackageInfo(ctx.packageName, 0).versionName } catch (_: Exception) { null } ?: "1.0"

    fun userAgent(ctx: Context) = "JarvisApp/android/${version(ctx)}"

    fun info(ctx: Context, caps: List<String>): JSONObject = JSONObject()
        .put("platform", "android")
        .put("device", "phone")
        .put("name", name(ctx))
        .put("version", version(ctx))
        .put("id", Prefs.deviceId(ctx))
        .put("caps", JSONArray(caps))
}
