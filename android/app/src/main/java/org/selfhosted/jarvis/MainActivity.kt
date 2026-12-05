package org.selfhosted.jarvis

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.provider.Settings
import android.view.WindowInsets
import android.view.WindowManager
import android.webkit.CookieManager
import android.webkit.JavascriptInterface
import android.webkit.PermissionRequest
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.FrameLayout
import android.widget.Toast
import org.json.JSONObject

/**
 * The Jarvis web client full screen, with the native bridge of NATIVE.md: the page calls
 * window.JarvisNative.post(json) and gets answers and events through window.jarvisNative(json).
 */
class MainActivity : Activity(), Host {
    companion object {
        const val ACTION_LISTEN = "org.selfhosted.jarvis.LISTEN"
        const val EXTRA_WAKE = "wake"
        const val EXTRA_TOGGLE_WAKE = "toggle_wake"
        private const val BG = 0xFF04070D.toInt()

        @Volatile var visible = false
        @Volatile var current: MainActivity? = null

        fun listenIntent(ctx: Context): Intent =
            Intent(ctx, MainActivity::class.java).setAction(ACTION_LISTEN).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
    }

    private lateinit var web: WebView
    private lateinit var ear: Ear
    private val main = Handler(Looper.getMainLooper())
    private var pageReady = false
    private val waiting = HashMap<Int, (Boolean) -> Unit>()
    private var nextCode = 100
    override val ctx: Context get() = this

    @Suppress("DEPRECATION")
    @SuppressLint("SetJavaScriptEnabled")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        current = this
        CallTranslate.init(this)
        Handler(Looper.getMainLooper()).postDelayed({ CallTranslate.askOnce() }, 1500)
        val root = FrameLayout(this)
        root.setBackgroundColor(BG)
        web = WebView(this)
        web.setBackgroundColor(BG)
        root.addView(web, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
        setContentView(root)
        // Android 15 draws apps edge to edge: keep the page clear of the status bar, navigation bar and keyboard
        root.setOnApplyWindowInsetsListener { v, insets ->
            if (Build.VERSION.SDK_INT >= 30) {
                val b = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.ime() or WindowInsets.Type.displayCutout())
                v.setPadding(b.left, b.top, b.right, b.bottom)
                WindowInsets.CONSUMED
            } else {
                v.setPadding(insets.systemWindowInsetLeft, insets.systemWindowInsetTop, insets.systemWindowInsetRight, insets.systemWindowInsetBottom)
                insets.consumeSystemWindowInsets()
            }
        }

        web.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            mediaPlaybackRequiresUserGesture = false     // Jarvis' voice plays without a tap
            userAgentString = "$userAgentString ${Device.userAgent(this@MainActivity)}"
        }
        CookieManager.getInstance().apply { setAcceptCookie(true); setAcceptThirdPartyCookies(web, true) }
        web.webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView, req: WebResourceRequest): Boolean {
                val u = req.url
                if ((u.scheme == "https" || u.scheme == "http") && u.host == Device.HOST) return false
                try { startActivity(Intent(Intent.ACTION_VIEW, u).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) } catch (_: ActivityNotFoundException) {}
                return true
            }
            override fun onPageStarted(view: WebView, url: String?, favicon: android.graphics.Bitmap?) { pageReady = false }
            override fun onPageFinished(view: WebView, url: String?) {
                pageReady = true
                CookieManager.getInstance().flush()
                LinkService.reconnectIfDown()       // just signed in? connect the background link now
            }
        }
        web.webChromeClient = object : WebChromeClient() {
            // the page may also record through the browser (server speech engine)
            override fun onPermissionRequest(request: PermissionRequest) {
                main.post {
                    val audio = PermissionRequest.RESOURCE_AUDIO_CAPTURE
                    if (request.origin.host != Device.HOST || !request.resources.contains(audio)) { request.deny(); return@post }
                    ensure(arrayOf(Manifest.permission.RECORD_AUDIO)) { ok -> if (ok) request.grant(arrayOf(audio)) else request.deny() }
                }
            }
        }
        web.addJavascriptInterface(Bridge(), "JarvisNative")
        ear = Ear(this) { ev ->
            val e = ev.optString("event")
            if (e == "speech_end" || e == "speech_error") LinkService.earBusy(false)
            send(ev)
        }

        web.loadUrl(urlFor(intent))
        handleExtras(intent, fresh = true)

        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
        askBatteryOnce()
        if (Prefs.link(this)) LinkService.start(this)
    }

    /** Samsung puts apps to sleep: ask once to let the background link run unrestricted. */
    @SuppressLint("BatteryLife")
    private fun askBatteryOnce() {
        val pm = getSystemService(PowerManager::class.java)
        if (pm.isIgnoringBatteryOptimizations(packageName) || !Prefs.once(this, "battery")) return
        try { startActivity(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:$packageName"))) } catch (_: Exception) {}
    }

    private fun urlFor(i: Intent?): String =
        if (i?.action == ACTION_LISTEN || i?.hasExtra(EXTRA_WAKE) == true) Device.BASE + "?listen=1" else Device.BASE

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleExtras(intent, fresh = false)
    }

    private fun handleExtras(i: Intent, fresh: Boolean) {
        if (i.getBooleanExtra(EXTRA_TOGGLE_WAKE, false)) {
            i.removeExtra(EXTRA_TOGGLE_WAKE)
            setWake(!Prefs.wake(this)) { ok, _, err ->
                Toast.makeText(this, if (ok) (if (Prefs.wake(this)) "Hey Jarvis is on" else "Hey Jarvis is off") else "Hey Jarvis needs the microphone ($err)", Toast.LENGTH_SHORT).show()
            }
        }
        if (i.hasExtra(EXTRA_WAKE)) {
            // said "Hey Jarvis": show over the lock screen and let the page listen for the command
            if (Build.VERSION.SDK_INT >= 27) { setShowWhenLocked(true); setTurnScreenOn(true) }
            else {
                @Suppress("DEPRECATION")
                window.addFlags(WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED or WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON)
            }
            val rest = i.getStringExtra(EXTRA_WAKE) ?: ""
            i.removeExtra(EXTRA_WAKE)
            if (!fresh) {
                if (pageReady) send(JSONObject().put("event", "wake").put("text", rest)) else web.loadUrl(Device.BASE + "?listen=1")
            }
        } else if (!fresh && i.action == ACTION_LISTEN) {
            i.action = Intent.ACTION_MAIN
            web.loadUrl(Device.BASE + "?listen=1")
        }
    }

    // ---------- bridge ----------
    inner class Bridge {
        @JavascriptInterface fun post(json: String) { main.post { handle(json) } }
    }

    private fun handle(json: String) {
        if (Uri.parse(web.url ?: "").host != Device.HOST) return          // only the Jarvis page may use the bridge
        val m = try { JSONObject(json) } catch (e: Exception) { return }
        val id = m.opt("id")
        val action = m.optString("action")
        val args = m.optJSONObject("args") ?: JSONObject()
        val done: Done = { ok, data, err -> reply(id, ok, data, err) }
        when (action) {
            "info" -> done(true, Device.info(this, Device.PAGE_CAPS), null)
            "listen.start" -> ensure(arrayOf(Manifest.permission.RECORD_AUDIO)) { ok ->
                if (!ok) { done(false, null, "permission"); return@ensure }
                val lang = args.optString("lang", "en-IN").ifBlank { "en-IN" }
                Prefs.setLang(this, lang)
                done(true, null, null)
                LinkService.earBusy(true)                   // the wake detector lets go of the mic first
                ear.start(lang, args.optBoolean("continuous", false))
            }
            "listen.stop" -> { ear.stop(); LinkService.listenStopped(); done(true, null, null) }
            // record one sentence natively (the WebView mic hears silence while the wake detector has the mic)
            "listen.record" -> ensure(arrayOf(Manifest.permission.RECORD_AUDIO)) { ok ->
                if (!ok) { done(false, null, "permission"); return@ensure }
                ear.stop()
                LinkService.earBusy(true)
                Thread {
                    val wav = try { Recorder.utterance(args.optInt("waitMs", 8000)) } catch (e: Exception) { null }
                    runOnUiThread {
                        LinkService.listenStopped()
                        if (wav == null) done(false, null, "nothing heard")
                        else done(true, JSONObject().put("wav", android.util.Base64.encodeToString(wav, android.util.Base64.NO_WRAP)), null)
                    }
                }.start()
            }
            "wake.get" -> done(true, wakeState(), null)
            "wake.status" -> done(true, LinkService.instance?.wakeStatus() ?: JSONObject().put("service", false), null)
            "speaking" -> { LinkService.pageTalking = args.optBoolean("on", false); done(true, null, null) }
            "wake.set" -> setWake(args.optBoolean("on", false), done)
            else -> Actions.run(this, action, args, done)
        }
    }

    private fun wakeState() = JSONObject().put("on", Prefs.wake(this)).put("overlay", Settings.canDrawOverlays(this))

    /** "Hey Jarvis" on/off. Needs the microphone; "display over other apps" lets it bring Jarvis to the front. */
    private fun setWake(on: Boolean, done: Done) {
        if (!on) {
            Prefs.setWake(this, false)
            LinkService.start(this)
            return done(true, wakeState(), null)
        }
        ensure(arrayOf(Manifest.permission.RECORD_AUDIO)) { ok ->
            if (!ok) { done(false, null, "permission"); return@ensure }
            Prefs.setWake(this, true)
            LinkService.start(this)                 // from the foreground, so it may take the microphone type
            if (!Settings.canDrawOverlays(this)) {
                Toast.makeText(this, "Allow Jarvis to display over other apps so “Hey Jarvis” can bring it up", Toast.LENGTH_LONG).show()
                try { startActivity(Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION, Uri.parse("package:$packageName"))) } catch (_: Exception) {}
            }
            done(true, wakeState(), null)
        }
    }

    private fun reply(id: Any?, ok: Boolean, data: Any?, err: String?) {
        val j = JSONObject().put("id", id ?: JSONObject.NULL).put("ok", ok)
        if (ok) j.put("data", data ?: JSONObject.NULL) else j.put("error", err ?: "failed")
        send(j)
    }

    private fun send(j: JSONObject) {
        main.post { web.evaluateJavascript("window.jarvisNative && window.jarvisNative($j)", null) }
    }

    // ---------- Host ----------
    override fun ensure(perms: Array<String>, cb: (Boolean) -> Unit) {
        val missing = perms.filter { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }
        if (missing.isEmpty()) { cb(true); return }
        val code = nextCode++
        waiting[code] = cb
        requestPermissions(missing.toTypedArray(), code)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        val cb = waiting.remove(requestCode) ?: return
        cb(grantResults.isNotEmpty() && grantResults.all { it == PackageManager.PERMISSION_GRANTED })
    }

    override fun launch(i: Intent, label: String): Boolean { startActivity(i); return true }

    // ---------- lifecycle ----------
    override fun onStart() {
        super.onStart()
        visible = true
        LinkService.uiChanged()
        // hands-free runs in the background, where Android can't ask: ask once, up front, for what its actions need
        val all = arrayOf(Manifest.permission.RECORD_AUDIO, Manifest.permission.READ_CALENDAR, Manifest.permission.WRITE_CALENDAR,
            Manifest.permission.READ_CONTACTS, Manifest.permission.CALL_PHONE, Manifest.permission.SEND_SMS)
        val prefs = getSharedPreferences("jarvis", MODE_PRIVATE)
        if (all.any { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED } && prefs.getInt("asked_all", 0) < 2) {
            prefs.edit().putInt("asked_all", prefs.getInt("asked_all", 0) + 1).apply()
            main.postDelayed({ ensure(all) { } }, 800)
        }
        // coming back from Settings after allowing the microphone: take the microphone type now
        if (Prefs.wake(this) && Prefs.link(this)) LinkService.start(this)
    }

    override fun onStop() {
        visible = false
        ear.stop()
        CookieManager.getInstance().flush()
        if (Build.VERSION.SDK_INT >= 27) { setShowWhenLocked(false); setTurnScreenOn(false) }
        LinkService.uiChanged()
        super.onStop()
    }

    @Deprecated("Activity back handling")
    override fun onBackPressed() { if (web.canGoBack()) web.goBack() else moveTaskToBack(true) }

    override fun onDestroy() {
        if (current === this) current = null
        ear.stop(quiet = true)
        web.destroy()
        super.onDestroy()
    }
}
