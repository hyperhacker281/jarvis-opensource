package org.selfhosted.jarvis

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.RemoteInput
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.provider.Settings
import io.github.muntashirakon.adb.AbsAdbConnectionManager
import io.github.muntashirakon.adb.android.AdbMdns
import org.bouncycastle.asn1.x500.X500Name
import org.bouncycastle.cert.jcajce.JcaX509v3CertificateBuilder
import org.bouncycastle.operator.jcajce.JcaContentSignerBuilder
import java.io.File
import java.io.InputStream
import java.math.BigInteger
import java.net.InetSocketAddress
import java.net.Socket
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.PrivateKey
import java.security.SecureRandom
import java.security.cert.Certificate
import java.security.cert.CertificateFactory
import java.security.spec.PKCS8EncodedKeySpec
import java.util.Date
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/**
 * Jarvis' built-in replacement for Shizuku.
 *  - pairs with Wireless debugging once (the owner types the pairing code into a Jarvis notification),
 *  - starts its own shell helper (tap.TapServer) over that link; the helper lives until the phone restarts,
 *  - grants Jarvis WRITE_SECURE_SETTINGS, so later (after a reboot) Jarvis switches Wireless debugging on by itself,
 *    starts the helper and switches it off again — no Developer options, no laptop, no second app.
 */
object ShellHelper {
    private const val PORT = 47391
    const val HELPER_VERSION = 7   // must match tap/TapServer.java VERSION
    private const val CH = "setup"
    private const val NOTE_ID = 7301
    const val ACTION_PAIR = "org.selfhosted.jarvis.PAIR"
    private const val KEY_CODE = "code"

    private val io = Executors.newSingleThreadExecutor()
    private lateinit var app: Context
    fun init(ctx: Context) { if (!::app.isInitialized) app = ctx.applicationContext }

    private fun log(s: String) = CallTranslate.log("helper: $s")
    private fun sp() = app.getSharedPreferences("shell", 0)
    private fun token(): String = sp().getString("token", null) ?: java.util.UUID.randomUUID().toString().replace("-", "").also { sp().edit().putString("token", it).apply() }
    fun paired() = sp().getBoolean("paired", false)
    fun canToggle() = app.checkSelfPermission("android.permission.WRITE_SECURE_SETTINGS") == PackageManager.PERMISSION_GRANTED

    // ---------------- talking to the helper ----------------
    private fun request(cmd: String, timeout: Int = 2000): Socket {
        val s = Socket()
        s.connect(InetSocketAddress("127.0.0.1", PORT), timeout)
        s.getOutputStream().apply { write("${token()} $cmd\n".toByteArray()); flush() }
        return s
    }

    /** Helper version if it is running (and ours), else 0. Blocking. */
    fun ping(): Int = try {
        request("PING").use { s -> s.soTimeout = 2000; s.getInputStream().bufferedReader().readLine()?.split(' ')?.getOrNull(1)?.toIntOrNull() ?: 0 }
    } catch (_: Exception) { 0 }

    /** Phone setting through the helper ("wifi" "off", "brightness" "40"); returns the helper's reply. Blocking. */
    fun setting(name: String, value: String): String =
        request("SET $name $value", 4000).use { s -> s.soTimeout = 8000; s.getInputStream().bufferedReader().readLine() ?: "ERR no reply" }

    /** Call audio (16 kHz mono PCM) until the stream is closed. Blocking. */
    fun tap(source: Int): InputStream = request("TAP $source").getInputStream()

    /** What the phone itself plays (helper v5, Android 13+): the open socket, after the helper's "OK" line; throws with its "ERR ..." text. Blocking. */
    fun play(): Socket {
        val s = request("PLAY ${android.os.Process.myUid()}")
        try {
            s.soTimeout = 5000
            val inp = s.getInputStream()
            val line = StringBuilder()
            while (true) { val c = inp.read(); if (c < 0 || c == '\n'.code) break; line.append(c.toChar()); if (line.length > 300) break }
            if (line.toString() != "OK") throw java.io.IOException(line.toString().removePrefix("ERR ").ifEmpty { "helper closed the stream" })
            s.soTimeout = 3000   // the capture delivers silence while nothing plays; no data for 3 s = stuck
            return s
        } catch (e: Exception) { try { s.close() } catch (_: Exception) {}; throw e }
    }

    /**
     * The far side of a meeting / VoIP app (helper v6): the open socket after the helper's "OK <method>" line
     * (render = copy of the playback, loop = rerouted + played back by the helper). Throws with the helper's error.
     */
    fun voip(mode: String = "auto"): Pair<Socket, String> {
        val s = request("VOIP $mode")
        try {
            s.soTimeout = 6000
            val line = readLine(s.getInputStream())
            if (!line.startsWith("OK")) throw java.io.IOException(line.removePrefix("ERR ").ifEmpty { "helper closed the stream" })
            s.soTimeout = 0
            return s to line.removePrefix("OK").trim()
        } catch (e: Exception) { try { s.close() } catch (_: Exception) {}; throw e }
    }

    private fun readLine(inp: InputStream): String {
        val b = java.io.ByteArrayOutputStream()
        while (true) { val c = inp.read(); if (c < 0 || c == '\n'.code) break; b.write(c); if (b.size() > 20000) break }
        return b.toString("UTF-8")
    }

    /** One-line JSON answers of the helper (WHO, PROBE n). Blocking. */
    fun json(cmd: String, timeoutMs: Int = 4000): org.json.JSONObject =
        request(cmd, 2000).use { s -> s.soTimeout = timeoutMs; org.json.JSONObject(readLine(s.getInputStream()).ifEmpty { "{}" }) }

    /** Helper v7: `screencap` (raw RGBA with its small header, or PNG) / a short `screenrecord` MP4. Blocking. */
    fun shot(png: Boolean = false): ByteArray = bytes(if (png) "SHOT png" else "SHOT", 8000)
    fun record(seconds: Int): ByteArray = bytes("REC $seconds", seconds * 1000 + 15000)

    private fun bytes(cmd: String, timeoutMs: Int): ByteArray = request(cmd, 2000).use { s ->
        s.soTimeout = timeoutMs
        val inp = java.io.BufferedInputStream(s.getInputStream(), 1 shl 16)
        val line = readLine(inp)
        if (!line.startsWith("OK ")) throw java.io.IOException(line.removePrefix("ERR ").ifEmpty { "helper closed the stream (old helper?)" })
        val n = line.substring(3).trim().toInt()
        val b = ByteArray(n); var got = 0
        while (got < n) { val r = inp.read(b, got, n - got); if (r < 0) throw java.io.EOFException("got $got of $n"); got += r }
        b
    }

    /** Last part of the helper's own log. Blocking. */
    fun helperLog(): String = request("LOG").use { s -> s.soTimeout = 3000; String(s.getInputStream().readBytes()) }

    /** Updates Jarvis from an APK in its own files folder through the helper (pm install -r; same signing key only). */
    fun install(path: String): String = request("INSTALL $path", 2000).use { s -> s.soTimeout = 15000; readLine(s.getInputStream()) }

    // ---------------- the wireless-debugging link ----------------
    private class Adb(private val ctx: Context) : AbsAdbConnectionManager() {
        private val key: PrivateKey
        private val cert: Certificate
        init {
            setApi(android.os.Build.VERSION.SDK_INT)
            val kf = File(ctx.filesDir, "adb.key"); val cf = File(ctx.filesDir, "adb.crt")
            if (kf.isFile && cf.isFile) {
                key = KeyFactory.getInstance("RSA").generatePrivate(PKCS8EncodedKeySpec(kf.readBytes()))
                cert = CertificateFactory.getInstance("X.509").generateCertificate(cf.inputStream())
            } else {
                val kp = KeyPairGenerator.getInstance("RSA").apply { initialize(2048, SecureRandom()) }.generateKeyPair()
                val name = X500Name("CN=Jarvis")
                val now = System.currentTimeMillis()
                val holder = JcaX509v3CertificateBuilder(name, BigInteger.valueOf(now), Date(now - 86_400_000L), Date(now + 30L * 365 * 86_400_000L), name, kp.public)
                    .build(JcaContentSignerBuilder("SHA256withRSA").build(kp.private))
                key = kp.private
                cert = CertificateFactory.getInstance("X.509").generateCertificate(holder.encoded.inputStream())
                kf.writeBytes(key.encoded); cf.writeBytes(cert.encoded)
            }
        }
        override fun getPrivateKey() = key
        override fun getCertificate() = cert
        override fun getDeviceName() = "Jarvis"
    }

    /** Finds a Wireless debugging port (pairing or connect) on this phone. */
    private fun discover(type: String, ms: Long): Int? {
        var port: Int? = null
        val l = CountDownLatch(1)
        val m = AdbMdns(app, type) { _, p -> if (p > 0 && port == null) { port = p; l.countDown() } }
        m.start()
        l.await(ms, TimeUnit.MILLISECONDS)
        m.stop()
        return port
    }

    private fun onWifi(): Boolean = try {
        val cm = app.getSystemService(ConnectivityManager::class.java)
        cm.getNetworkCapabilities(cm.activeNetwork)?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true
    } catch (_: Exception) { false }

    /** Runs the helper start command over the wireless-debugging link. Blocking. */
    private fun startOverAdb(): Boolean {
        val port = discover(AdbMdns.SERVICE_TYPE_TLS_CONNECT, 6000) ?: run { log("no wireless-debugging port"); return false }
        Adb(app).use { adb ->
            adb.setHostAddress("127.0.0.1")
            if (!adb.connect(port)) { log("adb connect failed"); return false }
            // the helper's own tiny dex (built from tap/TapServer.java): copy it where the shell user can load it
            val ext = app.getExternalFilesDir(null)!!.resolve("tap.dex")
            app.assets.open("tap/tap.dex").use { i -> ext.outputStream().use { i.copyTo(it) } }
            val dex = "/data/local/tmp/jarvis-tap.dex"
            // copy first; then start it fully detached (own session, subshell) and give it a second before the link
            // closes: a background "cp && start" job was killed together with the adb shell before it detached
            val cmd = "cp '${ext.path}' $dex; (CLASSPATH=$dex setsid app_process / org.selfhosted.jarvis.tap.TapServer $PORT ${token()} </dev/null >/data/local/tmp/jarvis-start.log 2>&1 &); sleep 2"
            adb.openStream("shell:$cmd").use { s -> try { s.openInputStream().readBytes() } catch (_: Exception) {} }
            if (!canToggle()) {
                adb.openStream("shell:pm grant ${app.packageName} android.permission.WRITE_SECURE_SETTINGS").use { s ->
                    try { s.openInputStream().readBytes() } catch (_: Exception) {}   // the stream closing early is normal
                }
                log("permission to switch wireless debugging: " + if (canToggle()) "yes" else "no")
            }
        }
        for (i in 0 until 60) { if (ping() > 0) return true; Thread.sleep(250) }
        log("helper did not answer")
        return false
    }

    @Volatile private var busy = false

    /**
     * Makes sure the helper runs. Turns Wireless debugging on for a few seconds if Jarvis may (and we're on Wi-Fi),
     * restores it afterwards. cb(true) when the helper answers. Never blocks the caller.
     */
    fun ensure(why: String, cb: (Boolean, String) -> Unit = { _, _ -> }) {
        if (busy) { cb(false, "starting"); return }
        busy = true
        io.execute {
            var res = false; var msg = ""
            try {
                val v = ping()
                if (v == HELPER_VERSION) { res = true; return@execute }
                if (v > 0) try { request("QUIT").use { it.getInputStream().read() } } catch (_: Exception) {}   // old helper after an update
                if (!paired()) { msg = "setup"; notifySetup(); return@execute }
                val cr = app.contentResolver
                val was = Settings.Global.getInt(cr, "adb_wifi_enabled", 0)
                if (was == 0) {
                    if (!canToggle()) { msg = "debugging off"; notifySetup(); return@execute }
                    if (!onWifi()) { msg = "no wifi"; return@execute }
                    Settings.Global.putInt(cr, "adb_wifi_enabled", 1)
                    Thread.sleep(2500)
                }
                try { res = startOverAdb() } finally {
                    if (was == 0 && canToggle()) Settings.Global.putInt(cr, "adb_wifi_enabled", 0)
                }
                if (!res) msg = "start failed"
                log("start ($why): " + if (res) "running" else msg)
            } catch (e: Exception) {
                msg = e.javaClass.simpleName + ": " + e.message
                log("start ($why) error: $msg")
                if (e.javaClass.simpleName.contains("PairingRequired")) { sp().edit().putBoolean("paired", false).apply(); notifySetup() }
            } finally {
                busy = false
                cb(res, msg)
            }
        }
    }

    // ---------------- one-time pairing ----------------
    /** Developer options, scrolled to Wireless debugging where the phone supports it. */
    fun openDebugSettings() {
        val i = Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            .putExtra(":settings:fragment_args_key", "toggle_adb_wireless")
        try { app.startActivity(i) } catch (e: Exception) { log("open settings: $e") }
    }

    /** Notification: open Wireless debugging → "Pair device with pairing code", type the code here. */
    fun notifySetup() {
        val nm = app.getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel(CH, "Setup", NotificationManager.IMPORTANCE_HIGH).apply { description = "One-time setup steps"; setSound(null, null) })
        val reply = PendingIntent.getBroadcast(app, 41, Intent(app, PairReceiver::class.java).setAction(ACTION_PAIR),
            PendingIntent.FLAG_MUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val input = RemoteInput.Builder(KEY_CODE).setLabel("6-digit pairing code").build()
        val act = android.app.Notification.Action.Builder(null, "Enter pairing code", reply).addRemoteInput(input).build()
        val dev = PendingIntent.getActivity(app, 42, Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), PendingIntent.FLAG_IMMUTABLE)
        val n = android.app.Notification.Builder(app, CH)
            .setSmallIcon(R.drawable.ic_notif)
            .setContentTitle("Set up call translate (once)")
            .setStyle(android.app.Notification.BigTextStyle().bigText(
                "Developer options → Wireless debugging → “Pair device with pairing code”. Keep that code on screen, pull this notification down and tap “Enter pairing code”."))
            .setContentIntent(dev)
            .addAction(act)
            .setOngoing(false)
            .build()
        try { nm.notify(NOTE_ID, n) } catch (e: SecurityException) { log("notify: $e") }
    }

    private fun note(text: String, done: Boolean) {
        val nm = app.getSystemService(NotificationManager::class.java)
        val n = android.app.Notification.Builder(app, CH).setSmallIcon(R.drawable.ic_notif)
            .setContentTitle(if (done) "Call translate is ready" else "Call translate setup")
            .setContentText(text).setTimeoutAfter(if (done) 15_000 else 60_000).build()
        try { nm.notify(NOTE_ID, n) } catch (_: SecurityException) {}
    }

    fun pair(code: String) {
        note("Pairing…", false)
        io.execute {
            try {
                val port = discover(AdbMdns.SERVICE_TYPE_TLS_PAIRING, 8000)
                    ?: run { note("Couldn't find the pairing dialog. Keep “Pair device with pairing code” open and try again.", false); notifySetup(); return@execute }
                val ok = Adb(app).use { it.pair("127.0.0.1", port, code.trim()) }
                if (!ok) { note("Pairing failed — check the code.", false); notifySetup(); return@execute }
                sp().edit().putBoolean("paired", true).apply()
                log("paired")
                Thread.sleep(1500)
                val started = try { startOverAdb() } catch (e: Exception) { log("start after pair: $e"); false }
                note(if (started) "Paired. Wireless debugging can be switched off — Jarvis turns it on by itself when needed." else "Paired, but the helper didn't start yet. Jarvis will retry.", started)
            } catch (e: Exception) {
                log("pair: $e")
                note("Pairing failed: ${e.message}", false); notifySetup()
            }
        }
    }

    class PairReceiver : BroadcastReceiver() {
        override fun onReceive(ctx: Context, i: Intent) {
            init(ctx); CallTranslate.init(ctx)
            val code = RemoteInput.getResultsFromIntent(i)?.getCharSequence(KEY_CODE)?.toString()?.filter { it.isDigit() } ?: return
            pair(code)
        }
    }
}
