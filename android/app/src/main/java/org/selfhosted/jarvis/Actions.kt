package org.selfhosted.jarvis

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ActivityNotFoundException
import android.content.ContentUris
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.media.AudioManager
import android.net.Uri
import android.os.BatteryManager
import android.os.Build
import android.provider.AlarmClock
import android.provider.CalendarContract
import android.util.Log
import android.provider.ContactsContract
import android.telephony.SmsManager
import android.view.KeyEvent
import org.json.JSONArray
import org.json.JSONObject
import java.time.Instant
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.ZoneOffset
import java.time.ZonedDateTime
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/** ok, data, error */
typealias Done = (Boolean, Any?, String?) -> Unit

/** Who runs an action: the activity (can ask for permissions, is in front) or the background link service. */
interface Host {
    val ctx: Context
    /** Calls back true when all [perms] are granted (the activity asks for them; the service cannot). */
    fun ensure(perms: Array<String>, cb: (Boolean) -> Unit)
    /** Starts an activity; false when Android would block it from the background (a tap notification is shown instead). */
    fun launch(i: Intent, label: String): Boolean
}

/**
 * The device actions of NATIVE.md, shared by the page bridge (MainActivity) and the background link (LinkService).
 * Runs on the main thread.
 */
object Actions {
    val DEVICE = listOf(
        "timer.set", "alarm.set", "calendar.list", "calendar.add", "contacts.find", "call", "sms.send",
        "app.open", "url.open", "volume.set", "volume.change", "media", "battery", "flashlight", "music.play", "notify",
        "whatsapp.read", "whatsapp.send", "whatsapp.setup", "place.mark", "bubble.show", "bubble.hide", "screen.context",
        "calltranslate.status", "calltranslate.set", "calltranslate.setup", "calltranslate.start", "calltranslate.stop",
        "ambient.status", "ambient.set", "ambient.beat", "settings.set",
        "meetingtranslate.status", "meetingtranslate.set", "meetingtranslate.start", "meetingtranslate.stop",
        "meeting.probe", "meeting.who", "meeting.simulate", "helper.log", "app.update",
    ) + PanelActions.NAMES

    private const val CH_MESSAGES = "messages"

    fun run(h: Host, action: String, a: JSONObject, done: Done) {
        val ctx = h.ctx
        try {
            when (action) {
                "timer.set" -> {
                    val sec = a.optInt("seconds", 0)
                    if (sec <= 0) return done(false, null, "seconds missing")
                    val i = Intent(AlarmClock.ACTION_SET_TIMER)
                        .putExtra(AlarmClock.EXTRA_LENGTH, sec)
                        .putExtra(AlarmClock.EXTRA_SKIP_UI, true)
                    a.optString("label").takeIf { it.isNotBlank() }?.let { i.putExtra(AlarmClock.EXTRA_MESSAGE, it) }
                    launch(h, i, "set the timer", done)
                }
                "alarm.set" -> {
                    if (!a.has("hour")) return done(false, null, "hour missing")
                    val i = Intent(AlarmClock.ACTION_SET_ALARM)
                        .putExtra(AlarmClock.EXTRA_HOUR, a.optInt("hour"))
                        .putExtra(AlarmClock.EXTRA_MINUTES, a.optInt("minute", 0))
                        .putExtra(AlarmClock.EXTRA_SKIP_UI, true)
                    a.optString("label").takeIf { it.isNotBlank() }?.let { i.putExtra(AlarmClock.EXTRA_MESSAGE, it) }
                    a.optJSONArray("days")?.let { d ->
                        // 1 = Sunday … 7 = Saturday (NATIVE.md), the same as java.util.Calendar
                        val days = ArrayList<Int>()
                        for (k in 0 until d.length()) { val day = d.optInt(k); if (day in 1..7 && day !in days) days.add(day) }
                        if (days.isNotEmpty()) i.putExtra(AlarmClock.EXTRA_DAYS, days)
                    }
                    launch(h, i, "set the alarm", done)
                }
                "calendar.list" -> need(h, arrayOf(Manifest.permission.READ_CALENDAR), done) { done(true, calendarList(ctx, a), null) }
                "calendar.add" -> need(h, arrayOf(Manifest.permission.READ_CALENDAR, Manifest.permission.WRITE_CALENDAR), done) {
                    calendarAdd(ctx, a, done)
                }
                "contacts.find" -> need(h, arrayOf(Manifest.permission.READ_CONTACTS), done) { done(true, contacts(ctx, a.optString("name")), null) }
                "call" -> {
                    val n = a.optString("number").trim()
                    if (n.isEmpty()) return done(false, null, "number missing")
                    val uri = Uri.fromParts("tel", n, null)
                    h.ensure(arrayOf(Manifest.permission.CALL_PHONE)) { ok ->
                        launch(h, Intent(if (ok) Intent.ACTION_CALL else Intent.ACTION_DIAL, uri), "call $n", done)
                    }
                }
                "sms.send" -> {
                    val n = a.optString("number").trim()
                    val text = a.optString("text")
                    if (n.isEmpty() || text.isEmpty()) return done(false, null, "number and text needed")
                    need(h, arrayOf(Manifest.permission.SEND_SMS), done) {
                        @Suppress("DEPRECATION")
                        val sms = if (Build.VERSION.SDK_INT >= 31) ctx.getSystemService(SmsManager::class.java) else SmsManager.getDefault()
                        val parts = sms.divideMessage(text)
                        if (parts.size > 1) sms.sendMultipartTextMessage(n, null, parts, null, null)
                        else sms.sendTextMessage(n, null, text, null, null)
                        done(true, null, null)
                    }
                }
                "app.open" -> appOpen(h, a.optString("name"), done)
                "url.open" -> {
                    val u = a.optString("url").trim()
                    if (u.isEmpty()) return done(false, null, "url missing")
                    launch(h, Intent(Intent.ACTION_VIEW, Uri.parse(u)), "open $u", done)
                }
                "volume.set" -> { setVolume(ctx, a.optInt("level", 50)); done(true, null, null) }
                "volume.change" -> {
                    val level = setVolume(ctx, volume(ctx) + a.optInt("delta", 10))
                    done(true, JSONObject().put("level", level), null)
                }
                "media" -> {
                    val code = when (a.optString("key")) {
                        "play" -> KeyEvent.KEYCODE_MEDIA_PLAY
                        "pause" -> KeyEvent.KEYCODE_MEDIA_PAUSE
                        "next" -> KeyEvent.KEYCODE_MEDIA_NEXT
                        "prev", "previous" -> KeyEvent.KEYCODE_MEDIA_PREVIOUS
                        "toggle", "playpause" -> KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE
                        else -> return done(false, null, "unknown key")
                    }
                    val am = ctx.getSystemService(AudioManager::class.java)
                    am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_DOWN, code))
                    am.dispatchMediaKeyEvent(KeyEvent(KeyEvent.ACTION_UP, code))
                    done(true, null, null)
                }
                "battery" -> {
                    val bm = ctx.getSystemService(BatteryManager::class.java)
                    done(true, JSONObject().put("level", bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY)).put("charging", bm.isCharging), null)
                }
                "flashlight" -> {
                    val cm = ctx.getSystemService(CameraManager::class.java)
                    val id = cm.cameraIdList.firstOrNull { cm.getCameraCharacteristics(it).get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true }
                        ?: return done(false, null, "no flashlight")
                    cm.setTorchMode(id, a.optBoolean("on", true))
                    done(true, null, null)
                }
                "music.play" -> {
                    val songs = a.optJSONArray("songs") ?: return done(false, null, "songs missing")
                    val i = Intent().setClassName("org.selfhosted.encore", "org.selfhosted.encore.MainActivity")
                        .putExtra("jarvis_play", songs.toString())
                        .putExtra("jarvis_index", a.optInt("i", 0))
                    launch(h, i, "play in Encore", done)
                }
                "whatsapp.setup" -> {
                    if (!WaListener.enabled(ctx)) h.launch(WaListener.settingsIntent(), "allow notification access for WhatsApp")
                    else if (!WaSender.ready(ctx)) h.launch(Intent(android.provider.Settings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), "turn on Jarvis WhatsApp sending")
                    done(true, JSONObject().put("notifications", WaListener.enabled(ctx)).put("autoSend", WaSender.ready(ctx)), null)
                }
                "whatsapp.read" -> {
                    if (!WaListener.enabled(ctx)) { h.launch(WaListener.settingsIntent(), "allow notification access for WhatsApp"); return done(false, null, "notification access") }
                    done(true, WaListener.read(a.optString("chat"), a.optInt("limit", 8)), null)
                }
                "whatsapp.send" -> {
                    val text = a.optString("text").trim()
                    if (text.isEmpty()) return done(false, null, "text missing")
                    val number = a.optString("number").filter { it.isDigit() || it == '+' }
                    if (number.isEmpty()) {
                        if (!WaListener.enabled(ctx)) { h.launch(WaListener.settingsIntent(), "allow notification access for WhatsApp"); return done(false, null, "notification access") }
                        val chat = WaListener.reply(ctx, a.optString("to"), text) ?: return done(false, null, "no_chat")
                        return done(true, JSONObject().put("via", "reply").put("chat", chat), null)
                    }
                    // a recent chat with this person: answer through its notification (works with the phone locked)
                    if (WaListener.enabled(ctx)) WaListener.reply(ctx, a.optString("to"), text)?.let { return done(true, JSONObject().put("via", "reply").put("chat", it), null) }
                    // a new chat: open it with the message typed; the accessibility helper presses Send and closes WhatsApp
                    val km = ctx.getSystemService(android.app.KeyguardManager::class.java)
                    if (km.isKeyguardLocked) return done(false, null, "locked")
                    val digits = number.trimStart('+').let { if (it.startsWith("00")) it.drop(2) else it }
                    val auto = WaSender.ready(ctx)
                    if (auto) WaSender.arm(text)
                    val i = Intent(Intent.ACTION_VIEW, Uri.parse("https://wa.me/$digits?text=" + Uri.encode(text))).setPackage("com.whatsapp")
                    launch(h, i, "open WhatsApp with your message") { ok, d, e ->
                        if (!ok || !auto) return@launch done(ok, if (ok) JSONObject().put("via", "opened").put("chat", a.optString("to")) else d, e)
                        WaSender.await(8000) { sent -> done(true, JSONObject().put("via", if (sent) "auto" else "opened").put("chat", a.optString("to")), null) }
                    }
                }
                "place.mark" -> {
                    // location permission only lets Android tell us the Wi-Fi's name; without it the router fingerprint is used
                    h.ensure(arrayOf(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION)) { _ ->
                        val fp = Places.mark(ctx, a.optString("name", "home").ifBlank { "home" })
                        if (fp == null) done(false, null, "wifi: the phone is not on Wi-Fi")
                        else {
                            LinkService.placeSaved()
                            done(true, JSONObject().put("label", fp.optString("ssid").ifBlank { "router " + fp.optString("gw") }), null)
                        }
                    }
                }
                "bubble.show" -> {
                    if (Bubble.show(ctx)) done(true, null, null)
                    else {
                        ctx.startActivity(android.content.Intent(android.provider.Settings.ACTION_MANAGE_OVERLAY_PERMISSION,
                            android.net.Uri.parse("package:" + ctx.packageName)).addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK))
                        done(false, null, "overlay")
                    }
                }
                "bubble.hide" -> { Bubble.hide(ctx); done(true, null, null) }
                "settings.set" -> {
                    ShellHelper.init(ctx)
                    val name = a.optString("name"); val value = a.optString("value")
                    // the helper may need starting first (after a restart): ensure, then run on a background thread
                    ShellHelper.ensure("setting") { ok, msg ->
                        if (!ok) { done(false, null, "helper: $msg"); return@ensure }
                        Thread {
                            val r = try { ShellHelper.setting(name, value) } catch (e: Exception) { "ERR ${e.message}" }
                            android.os.Handler(android.os.Looper.getMainLooper()).post {
                                if (r.startsWith("OK")) done(true, JSONObject().put("name", name).put("value", value), null) else done(false, null, r)
                            }
                        }.start()
                    }
                }
                "ambient.status" -> { Ambient.init(ctx); done(true, Ambient.status(), null) }
                "ambient.beat" -> { Ambient.beatNow(ctx); done(true, Ambient.status(), null) }
                "ambient.set" -> {
                    Ambient.init(ctx)
                    if (a.has("lang")) Ambient.setLang(a.optString("lang"))
                    if (a.has("media")) Ambient.setMedia(ctx, a.optBoolean("media"))
                    if (a.has("on")) Ambient.set(ctx, a.optBoolean("on"))
                    done(true, Ambient.status(), null)
                }
                "calltranslate.status" -> { CallTranslate.init(ctx); done(true, CallTranslate.status(), null) }
                "calltranslate.set" -> { CallTranslate.init(ctx); CallTranslate.set(a); done(true, CallTranslate.status(), null) }
                "calltranslate.setup" -> { CallTranslate.init(ctx); done(true, JSONObject().put("helper", CallTranslate.setup()), null) }
                "calltranslate.start" -> { CallTranslate.init(ctx); CallTranslate.start("manual"); done(true, null, null) }
                "calltranslate.stop" -> { CallTranslate.stop("manual"); done(true, null, null) }
                "meetingtranslate.status" -> { CallTranslate.init(ctx); done(true, CallTranslate.status(), null) }
                "meetingtranslate.set" -> { CallTranslate.init(ctx); CallTranslate.set(a); done(true, CallTranslate.status(), null) }
                "meetingtranslate.start" -> { CallTranslate.init(ctx); CallTranslate.startMeeting("manual-meeting", a.optString("app", "Meeting")); done(true, null, null) }
                "meetingtranslate.stop" -> { CallTranslate.stop("manual"); CallTranslate.simulateStop(); done(true, null, null) }
                // far end for tests: speech played as a VoIP app plays it (USAGE_VOICE_COMMUNICATION, MODE_IN_COMMUNICATION)
                "meeting.simulate" -> {
                    CallTranslate.init(ctx)
                    if (a.optBoolean("stop")) CallTranslate.simulateStop()
                    else CallTranslate.simulate(a.optString("text", "Guten Tag, können Sie mich hören? Wir fangen gleich mit dem Meeting an."),
                        a.optString("lang", "de-DE"), a.optInt("seconds", 20).coerceIn(3, 300))
                    done(true, null, null)
                }
                // diagnostics through the shell helper (v6): what plays/records now, and every capture method's level
                "meeting.who", "meeting.probe", "helper.log" -> {
                    CallTranslate.init(ctx)
                    kotlin.concurrent.thread(isDaemon = true) {
                        try {
                            when (action) {
                                "meeting.who" -> done(true, ShellHelper.json("WHO"), null)
                                "meeting.probe" -> { val sec = a.optDouble("seconds", 1.5); done(true, ShellHelper.json("PROBE $sec", (sec * 12000 + 8000).toInt()), null) }
                                else -> done(true, JSONObject().put("log", ShellHelper.helperLog()), null)
                            }
                        } catch (e: Exception) { done(false, null, "helper: ${e.javaClass.simpleName}: ${e.message}") }
                    }
                }
                // self-update from a Jarvis APK on Clipvault / GitHub (the helper runs pm install; same signing key only)
                "app.update" -> {
                    val url = a.optString("url")
                    val allowed = BuildConfig.TRUSTED_DOWNLOAD_PREFIX.trimEnd('/')
                    if (!allowed.startsWith("https://") || !url.startsWith("$allowed/")) { done(false, null, "url not allowed"); return }
                    kotlin.concurrent.thread(isDaemon = true) {
                        try {
                            val f = ctx.getExternalFilesDir(null)!!.resolve("update.apk")
                            val c = (java.net.URL(url).openConnection() as java.net.HttpURLConnection).apply {
                                connectTimeout = 10000; readTimeout = 60000
                                if (url.startsWith("https://clipvault.")) setRequestProperty("X-Clipvault", "1")
                            }
                            if (c.responseCode !in 200..299) { done(false, null, "download HTTP ${c.responseCode}"); return@thread }
                            c.inputStream.use { i -> f.outputStream().use { i.copyTo(it) } }
                            val r = ShellHelper.install(f.path)
                            done(r.startsWith("OK"), JSONObject().put("helper", r).put("bytes", f.length()), if (r.startsWith("OK")) null else r)
                        } catch (e: Exception) { done(false, null, "${e.javaClass.simpleName}: ${e.message}") }
                    }
                }
                "screen.context" -> {
                    if (!ScreenReader.enabled(ctx)) {
                        ctx.startActivity(android.content.Intent(android.provider.Settings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK))
                        done(false, null, "accessibility")
                    } else {
                        ScreenReader.contextWithShot { d -> if (d == null) done(false, null, "no page") else done(true, d, null) }
                    }
                }
                "notify" -> {
                    // url (optional): tapping the notification opens it (e.g. the tailored resume)
                    val tap = a.optString("url").takeIf { it.startsWith("https://") || it.startsWith("http://") }?.let { u ->
                        PendingIntent.getActivity(ctx, u.hashCode(), Intent(Intent.ACTION_VIEW, android.net.Uri.parse(u)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
                            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
                    }
                    notify(ctx, a.optString("title", "Jarvis").ifBlank { "Jarvis" }, a.optString("body"), tap)
                    done(true, null, null)
                }
                in PanelActions.NAMES -> PanelActions.run(ctx, action, a, done)
                else -> done(false, null, "unsupported action: $action")
            }
        } catch (e: SecurityException) {
            done(false, null, "permission")
        } catch (e: Exception) {
            done(false, null, e.message ?: e.javaClass.simpleName)
        }
    }

    private fun need(h: Host, perms: Array<String>, done: Done, body: () -> Unit) {
        h.ensure(perms) { ok ->
            if (!ok) { done(false, null, "permission"); return@ensure }
            try { body() } catch (e: SecurityException) { done(false, null, "permission") } catch (e: Exception) { done(false, null, e.message ?: e.javaClass.simpleName) }
        }
    }

    private fun launch(h: Host, i: Intent, label: String, done: Done) {
        i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        try {
            if (h.launch(i, label)) done(true, null, null)
            else done(false, null, "background: tap the Jarvis notification on the phone to $label")
        } catch (e: ActivityNotFoundException) {
            done(false, null, "no app on the phone can $label")
        }
    }

    // ---------- time ----------
    fun iso(s: String?): Long? {
        if (s.isNullOrBlank()) return null
        val z = ZoneId.systemDefault()
        try { return OffsetDateTime.parse(s).toInstant().toEpochMilli() } catch (_: Exception) {}
        try { return ZonedDateTime.parse(s).toInstant().toEpochMilli() } catch (_: Exception) {}
        try { return Instant.parse(s).toEpochMilli() } catch (_: Exception) {}
        try { return LocalDateTime.parse(s).atZone(z).toInstant().toEpochMilli() } catch (_: Exception) {}
        try { return LocalDate.parse(s).atStartOfDay(z).toInstant().toEpochMilli() } catch (_: Exception) {}
        return null
    }

    private fun isoOut(ms: Long, allDay: Boolean): String =
        if (allDay) Instant.ofEpochMilli(ms).atZone(ZoneOffset.UTC).toLocalDate().toString()
        else OffsetDateTime.ofInstant(Instant.ofEpochMilli(ms), ZoneId.systemDefault()).toString()

    // ---------- calendar ----------
    private fun calendarList(ctx: Context, a: JSONObject): JSONArray {
        val from = iso(a.optString("from")) ?: LocalDate.now().atStartOfDay(ZoneId.systemDefault()).toInstant().toEpochMilli()
        val to = iso(a.optString("to")) ?: (from + 86_400_000L)
        val b = CalendarContract.Instances.CONTENT_URI.buildUpon()
        ContentUris.appendId(b, from); ContentUris.appendId(b, to)
        val cols = arrayOf(
            CalendarContract.Instances.TITLE, CalendarContract.Instances.BEGIN, CalendarContract.Instances.END,
            CalendarContract.Instances.ALL_DAY, CalendarContract.Instances.EVENT_LOCATION, CalendarContract.Instances.CALENDAR_DISPLAY_NAME,
        )
        val out = JSONArray()
        ctx.contentResolver.query(b.build(), cols, null, null, "${CalendarContract.Instances.BEGIN} ASC")?.use { c ->
            while (c.moveToNext() && out.length() < 200) {
                val allDay = c.getInt(3) == 1
                out.put(JSONObject()
                    .put("title", c.getString(0) ?: "")
                    .put("start", isoOut(c.getLong(1), allDay))
                    .put("end", isoOut(c.getLong(2), allDay))
                    .put("allDay", allDay)
                    .put("location", c.getString(4) ?: "")
                    .put("calendar", c.getString(5) ?: ""))
            }
        }
        return out
    }

    private fun calendarAdd(ctx: Context, a: JSONObject, done: Done) {
        val title = a.optString("title").ifBlank { return done(false, null, "title missing") }
        val start = iso(a.optString("start")) ?: return done(false, null, "start missing")
        val end = iso(a.optString("end"))?.takeIf { it > start } ?: (start + 3_600_000L)
        val cal = defaultCalendar(ctx) ?: return done(false, null, "no writable calendar on the phone")
        val v = ContentValues().apply {
            put(CalendarContract.Events.CALENDAR_ID, cal)
            put(CalendarContract.Events.TITLE, title)
            put(CalendarContract.Events.DTSTART, start)
            put(CalendarContract.Events.DTEND, end)
            put(CalendarContract.Events.EVENT_TIMEZONE, ZoneId.systemDefault().id)
            a.optString("location").takeIf { it.isNotBlank() }?.let { put(CalendarContract.Events.EVENT_LOCATION, it) }
        }
        val uri = ctx.contentResolver.insert(CalendarContract.Events.CONTENT_URI, v) ?: return done(false, null, "could not add the event")
        val id = ContentUris.parseId(uri)
        // an alert, so the phone actually notifies: reminders at the time itself, other events 10 minutes before
        val alert = a.optInt("alert", if (title.startsWith("Reminder", true)) 0 else 10)
        if (alert >= 0) try {
            ctx.contentResolver.insert(CalendarContract.Reminders.CONTENT_URI, ContentValues().apply {
                put(CalendarContract.Reminders.EVENT_ID, id)
                put(CalendarContract.Reminders.MINUTES, alert)
                put(CalendarContract.Reminders.METHOD, CalendarContract.Reminders.METHOD_ALERT)
            })
        } catch (e: Exception) { Log.w("Jarvis", "reminder alert", e) }
        done(true, JSONObject().put("id", id.toString()).put("alert", alert), null)
    }

    private fun defaultCalendar(ctx: Context): Long? {
        val cols = arrayOf(CalendarContract.Calendars._ID, CalendarContract.Calendars.IS_PRIMARY, CalendarContract.Calendars.ACCOUNT_TYPE)
        val sel = "${CalendarContract.Calendars.CALENDAR_ACCESS_LEVEL} >= ${CalendarContract.Calendars.CAL_ACCESS_CONTRIBUTOR} AND ${CalendarContract.Calendars.VISIBLE} = 1"
        var best: Long? = null
        var bestScore = -1
        ctx.contentResolver.query(CalendarContract.Calendars.CONTENT_URI, cols, sel, null, null)?.use { c ->
            while (c.moveToNext()) {
                val score = (if (c.getInt(1) == 1) 2 else 0) + (if (c.getString(2) == "com.google") 1 else 0)
                if (score > bestScore) { bestScore = score; best = c.getLong(0) }
            }
        }
        return best
    }

    // ---------- contacts ----------
    private fun contacts(ctx: Context, name: String): JSONArray {
        val q = name.trim()
        val out = JSONArray()
        if (q.isEmpty()) return out
        fun query(term: String): LinkedHashMap<String, LinkedHashSet<String>> {
            val found = LinkedHashMap<String, LinkedHashSet<String>>()
            ctx.contentResolver.query(
                ContactsContract.CommonDataKinds.Phone.CONTENT_URI,
                arrayOf(ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME, ContactsContract.CommonDataKinds.Phone.NUMBER),
                if (term == "*") null else "${ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME} LIKE ?", if (term == "*") null else arrayOf("%$term%"),
                "${ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME} ASC",
            )?.use { c ->
                while (c.moveToNext()) {
                    val n = c.getString(0) ?: continue
                    val num = c.getString(1)?.replace(Regex("[\\s()-]"), "") ?: continue
                    found.getOrPut(n) { LinkedHashSet() }.add(num)
                }
            }
            return found
        }
        var found = query(q)
        if (found.isEmpty() && q.contains(' ')) found = query(q.substringBefore(' '))
        // exact and starts-with matches first
        val ql = q.lowercase()
        val sorted = found.entries.sortedBy { (n, _) ->
            val l = n.lowercase()
            when { l == ql -> 0; l.startsWith(ql) -> 1; else -> 2 }
        }
        // "*": every contact with a number, so the brain can match spoken names fuzzily ("rahool" -> "Rahul Sharma")
        for ((n, nums) in sorted.take(if (q == "*") 3000 else 10)) out.put(JSONObject().put("name", n).put("phones", JSONArray(nums.toList())))
        return out
    }

    // ---------- apps ----------
    private fun norm(s: String) = s.lowercase().replace(Regex("[^\\p{L}\\p{N} ]"), "").replace(Regex("\\s+"), " ").trim()

    private fun lev(a: String, b: String): Int {
        val d = IntArray(b.length + 1) { it }
        for (i in 1..a.length) {
            var prev = d[0]; d[0] = i
            for (j in 1..b.length) {
                val t = d[j]
                d[j] = min(min(d[j] + 1, d[j - 1] + 1), prev + if (a[i - 1] == b[j - 1]) 0 else 1)
                prev = t
            }
        }
        return d[b.length]
    }

    private fun score(label: String, q: String): Double = when {
        label == q -> 1.0
        label.startsWith(q) -> 0.92
        label.split(' ').any { it == q } -> 0.88
        label.contains(q) -> 0.8
        q.contains(label) && label.length >= 3 -> 0.7
        label.replace(" ", "") == q.replace(" ", "") -> 0.95
        else -> 1.0 - lev(label, q).toDouble() / max(label.length, q.length)
    }

    private fun appOpen(h: Host, name: String, done: Done) {
        val q = norm(name.removePrefix("the ").removeSuffix(" app"))
        if (q.isEmpty()) return done(false, null, "name missing")
        val pm = h.ctx.packageManager
        val apps = pm.queryIntentActivities(Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER), 0)
        var best: Pair<String, String>? = null
        var bestScore = 0.0
        for (ri in apps) {
            val label = ri.loadLabel(pm).toString()
            val s = score(norm(label), q)
            if (s > bestScore) { bestScore = s; best = label to ri.activityInfo.packageName }
        }
        val (label, pkg) = best?.takeIf { bestScore >= 0.6 } ?: return done(false, null, "no app called $name")
        val i = pm.getLaunchIntentForPackage(pkg) ?: return done(false, null, "$label can't be opened")
        i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        try {
            if (h.launch(i, "open $label")) done(true, JSONObject().put("opened", label), null)
            else done(false, null, "background: tap the Jarvis notification on the phone to open $label")
        } catch (e: ActivityNotFoundException) { done(false, null, "$label can't be opened") }
    }

    // ---------- volume ----------
    private fun volume(ctx: Context): Int {
        val am = ctx.getSystemService(AudioManager::class.java)
        val mx = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC).coerceAtLeast(1)
        return (am.getStreamVolume(AudioManager.STREAM_MUSIC) * 100.0 / mx).roundToInt()
    }

    private fun setVolume(ctx: Context, level: Int): Int {
        val am = ctx.getSystemService(AudioManager::class.java)
        val mx = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC).coerceAtLeast(1)
        val steps = (level.coerceIn(0, 100) * mx / 100.0).roundToInt()
        am.setStreamVolume(AudioManager.STREAM_MUSIC, steps, AudioManager.FLAG_SHOW_UI)
        return volume(ctx)
    }

    // ---------- notifications ----------
    fun notify(ctx: Context, title: String, body: String, tap: PendingIntent? = null, id: Int = (System.currentTimeMillis() % 100000).toInt() + 1000) {
        val nm = ctx.getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel(CH_MESSAGES, "Messages from Jarvis", NotificationManager.IMPORTANCE_HIGH))
        if (Build.VERSION.SDK_INT >= 33 && ctx.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            throw SecurityException("notifications")
        val open = tap ?: PendingIntent.getActivity(ctx, 5, Intent(ctx, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        nm.notify(id, Notification.Builder(ctx, CH_MESSAGES)
            .setSmallIcon(R.drawable.ic_notif)
            .setContentTitle(title)
            .setContentText(body)
            .setStyle(Notification.BigTextStyle().bigText(body))
            .setContentIntent(open)
            .setAutoCancel(true)
            .build())
    }
}
