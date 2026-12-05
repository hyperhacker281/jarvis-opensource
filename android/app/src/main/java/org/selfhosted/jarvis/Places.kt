package org.selfhosted.jarvis

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiInfo
import android.net.wifi.WifiManager
import android.os.Build
import org.json.JSONObject
import java.net.Inet4Address

/**
 * Places for "remind me when I get home": a place = the Wi-Fi network the phone is on when he says "this is home".
 * A network is recognised by its name (SSID, readable when Jarvis has location permission) or, without it, by its
 * router address + subnet + DNS servers together. No GPS, no location history: only "joined / left this Wi-Fi".
 */
object Places {
    private fun sp(ctx: Context) = ctx.getSharedPreferences("places", Context.MODE_PRIVATE)

    /** The Wi-Fi the phone is on now: {ssid?, gw, net, dns}, or null when not on Wi-Fi. */
    @Suppress("DEPRECATION")
    fun current(ctx: Context): JSONObject? {
        val cm = ctx.getSystemService(ConnectivityManager::class.java)
        val n = cm.allNetworks.firstOrNull { cm.getNetworkCapabilities(it)?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true } ?: return null
        val caps = cm.getNetworkCapabilities(n)
        val lp = cm.getLinkProperties(n) ?: return null
        val gw = lp.routes.firstOrNull { it.isDefaultRoute && it.gateway != null }?.gateway?.hostAddress ?: ""
        val v4 = lp.linkAddresses.firstOrNull { it.address is Inet4Address }
        val net = v4?.let { la ->
            val b = la.address.address; val p = la.prefixLength
            val ip = ((b[0].toInt() and 255) shl 24) or ((b[1].toInt() and 255) shl 16) or ((b[2].toInt() and 255) shl 8) or (b[3].toInt() and 255)
            val mask = if (p == 0) 0 else (-1 shl (32 - p))
            val m = ip and mask
            "${(m ushr 24) and 255}.${(m ushr 16) and 255}.${(m ushr 8) and 255}.${m and 255}/$p"
        } ?: ""
        val dns = lp.dnsServers.mapNotNull { it.hostAddress }.sorted().joinToString(",")
        var ssid: String? = null
        if (Build.VERSION.SDK_INT >= 29) (caps?.transportInfo as? WifiInfo)?.ssid?.let { ssid = it }
        if (ssid == null || ssid == WifiManager.UNKNOWN_SSID) {
            ssid = try { ctx.applicationContext.getSystemService(WifiManager::class.java).connectionInfo?.ssid } catch (_: Exception) { null }
        }
        ssid = ssid?.trim('"')?.takeIf { it.isNotBlank() && it != "<unknown ssid>" }
        return JSONObject().put("gw", gw).put("net", net).put("dns", dns).apply { ssid?.let { put("ssid", it) } }
    }

    fun mark(ctx: Context, name: String): JSONObject? {
        val fp = current(ctx) ?: return null
        val all = JSONObject(sp(ctx).getString("all", "{}") ?: "{}")
        all.put(name, fp)
        sp(ctx).edit().putString("all", all.toString()).apply()
        return fp
    }

    /** Which saved place this Wi-Fi is, if any. */
    fun match(ctx: Context, fp: JSONObject?): String? {
        fp ?: return null
        val all = JSONObject(sp(ctx).getString("all", "{}") ?: "{}")
        for (name in all.keys()) {
            val p = all.getJSONObject(name)
            val a = p.optString("ssid"); val b = fp.optString("ssid")
            if (a.isNotEmpty() && b.isNotEmpty()) { if (a == b) return name else continue }
            // one side has no name (no location permission at that moment): the router fingerprint must match fully
            if (p.optString("gw").isNotEmpty() && p.optString("gw") == fp.optString("gw") &&
                p.optString("net") == fp.optString("net") && p.optString("dns") == fp.optString("dns")) return name
        }
        return null
    }

    fun lastPlace(ctx: Context): String? = sp(ctx).getString("cur", null)
    fun setLastPlace(ctx: Context, v: String?) = sp(ctx).edit().putString("cur", v).apply()
}
