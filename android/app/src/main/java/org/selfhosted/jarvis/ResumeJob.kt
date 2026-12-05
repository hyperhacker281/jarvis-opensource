package org.selfhosted.jarvis

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.util.Base64
import android.webkit.CookieManager
import android.widget.Toast
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import kotlin.concurrent.thread

/**
 * "Make a tailored resume (+ cover letter) for this job", from the share sheet of any app (link, text, screenshot)
 * or the bubble's long-press menu (the screen: accessibility text + address + screenshot). The brain does the work
 * (POST /api/resume/job, then GET /api/resume/job/<id> until ready); this shows a progress notification, saves the
 * PDFs to Downloads/Jarvis and ends with a notification: tap = the resume in the resume app, buttons = the PDFs.
 */
object ResumeJob {
    private const val CH = "resume"
    private val main = Handler(Looper.getMainLooper())

    /** body: {url?, text?, title?, selected?, visible?, image?, app?}. */
    fun start(c: Context, body: JSONObject) {
        val ctx = c.applicationContext
        body.put("device", "phone")
        val cookie = try { CookieManager.getInstance().getCookie(Device.BASE) } catch (_: Exception) { null }
        val nid = 7000 + (System.currentTimeMillis() % 1000).toInt()
        if (cookie.isNullOrBlank()) {
            post(ctx, nid, "Jarvis: sign in first", "Open the Jarvis app once and log in, then try again.", done = true)
            return
        }
        post(ctx, nid, "Making your resume…", "Sending the job to Jarvis", done = false)
        thread(name = "resume-job", isDaemon = true) {
            try {
                var j = call("api/resume/job", cookie, body)
                val id = j.getString("id")
                val t0 = System.currentTimeMillis()
                var lastStep = ""
                while (j.optString("state") == "working" && System.currentTimeMillis() - t0 < 10 * 60_000) {
                    val step = j.optString("step")
                    if (step != lastStep) {
                        lastStep = step
                        post(ctx, nid, j.optString("title").ifBlank { "Making your resume…" }, step, done = false)
                    }
                    Thread.sleep(4000)
                    j = try { call("api/resume/job/$id", cookie, null) } catch (e: java.io.IOException) { j }
                }
                when (j.optString("state")) {
                    "queued" -> post(ctx, nid, "Jarvis: résumé queued", "Check the Resume Matcher dashboard for the result.", done = true)
                    "done" -> finished(ctx, nid, cookie, j)
                    "failed" -> post(ctx, nid, "Jarvis: resume failed", j.optString("error").ifBlank { "Something went wrong." }, done = true)
                    else -> post(ctx, nid, "Jarvis: still working", "The resume is taking long. Jarvis will notify you when it's ready.", done = true)
                }
            } catch (e: Exception) {
                post(ctx, nid, "Jarvis: resume failed", "Couldn't reach Jarvis (${e.message ?: e.javaClass.simpleName}).", done = true)
            }
        }
    }

    /** Bubble menu: the page under the bubble (accessibility text + address) and a screenshot without Jarvis' boxes. */
    fun fromScreen(c: Context) {
        val ctx = c.applicationContext
        val page = try { ScreenReader.context() } catch (_: Exception) { null }
        Shot.take({ bmp, how ->
            val body = JSONObject()
            page?.let { p ->
                for (k in listOf("url", "title", "text", "visible", "app")) p.optString(k).takeIf { it.isNotBlank() }?.let { body.put(k, it) }
            }
            if (bmp != null) {
                try { body.put("image", Base64.encodeToString(Shot.jpeg(bmp, 1600, 80), Base64.NO_WRAP)) } catch (_: Exception) {}
                bmp.recycle()
            }
            if (!body.has("image") && !body.has("text") && !body.has("url")) {
                Toast.makeText(ctx, "Jarvis can't see the screen ($how). Turn on Jarvis screen reading in Accessibility settings.", Toast.LENGTH_LONG).show()
                try { ctx.startActivity(Intent(android.provider.Settings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) } catch (_: Exception) {}
                return@take
            }
            Toast.makeText(ctx, "Jarvis is making a resume for this job…", Toast.LENGTH_SHORT).show()
            start(ctx, body)
        })
    }

    private fun call(path: String, cookie: String, body: JSONObject?): JSONObject {
        val c = (URL(Device.BASE + path).openConnection() as HttpURLConnection).apply {
            connectTimeout = 8000; readTimeout = 30_000
            setRequestProperty("Cookie", cookie); setRequestProperty("User-Agent", "JarvisApp/android")
            if (body != null) { requestMethod = "POST"; doOutput = true; setRequestProperty("Content-Type", "application/json") }
        }
        if (body != null) c.outputStream.use { it.write(body.toString().toByteArray()) }
        val code = c.responseCode
        val text = (if (code in 200..299) c.inputStream else c.errorStream)?.bufferedReader()?.readText() ?: ""
        if (code == 401) throw IllegalStateException("not signed in: open the Jarvis app and log in")
        if (code !in 200..299) throw IllegalStateException(try { JSONObject(text).optString("detail") } catch (_: Exception) { "HTTP $code" }.ifBlank { "HTTP $code" })
        return JSONObject(text)
    }

    private fun finished(ctx: Context, nid: Int, cookie: String, j: JSONObject) {
        val title = j.optString("title").ifBlank { "the job" }
        val link = j.optString("link")
        val files = mutableListOf<Pair<String, Uri>>()
        for ((label, key) in listOf("Resume PDF" to "pdf", "Cover letter" to "cover_pdf")) {
            val path = j.optString(key).trimStart('/')
            if (path.isBlank()) continue
            try { save(ctx, path, cookie, "${if (key == "pdf") "Resume" else "Cover_letter"}_${safe(title)}.pdf")?.let { files.add(label to it) } } catch (_: Exception) {}
        }
        val body = "Resume${if (j.has("cover_pdf")) " and cover letter" else ""} for $title are ready." +
            if (files.isNotEmpty()) " PDFs saved in Downloads/Jarvis." else ""
        post(ctx, nid, "Jarvis: resume ready", body, done = true, url = link, files = files)
    }

    private fun safe(s: String) = s.replace(Regex("[^\\w]+"), "_").trim('_').take(60)

    /** Downloads/Jarvis/<name> (MediaStore on Android 10+, the app's own folder before that). */
    private fun save(ctx: Context, path: String, cookie: String, name: String): Uri? {
        val c = (URL(Device.BASE + path).openConnection() as HttpURLConnection).apply {
            connectTimeout = 8000; readTimeout = 120_000; setRequestProperty("Cookie", cookie)
        }
        if (c.responseCode != 200) return null
        val bytes = c.inputStream.use { it.readBytes() }
        if (Build.VERSION.SDK_INT >= 29) {
            val cr = ctx.contentResolver
            val v = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, name)
                put(MediaStore.Downloads.MIME_TYPE, "application/pdf")
                put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/Jarvis")
            }
            val uri = cr.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, v) ?: return null
            cr.openOutputStream(uri)?.use { it.write(bytes) }
            return uri
        }
        return null
    }

    private fun post(ctx: Context, id: Int, title: String, text: String, done: Boolean, url: String = "", files: List<Pair<String, Uri>> = emptyList()) {
        try {
            val nm = ctx.getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(NotificationChannel(CH, "Resumes from Jarvis", NotificationManager.IMPORTANCE_HIGH))
            val tap = if (url.startsWith("http")) Intent(Intent.ACTION_VIEW, Uri.parse(url)) else Intent(ctx, MainActivity::class.java)
            val b = Notification.Builder(ctx, CH)
                .setSmallIcon(R.drawable.ic_notif)
                .setContentTitle(title)
                .setContentText(text)
                .setStyle(Notification.BigTextStyle().bigText(text))
                .setContentIntent(PendingIntent.getActivity(ctx, id, tap.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT))
                .setOngoing(!done)
                .setOnlyAlertOnce(!done)
                .setAutoCancel(done)
            if (!done) b.setProgress(0, 0, true)
            files.forEachIndexed { i, (label, uri) ->
                val v = Intent(Intent.ACTION_VIEW).setDataAndType(uri, "application/pdf")
                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
                b.addAction(Notification.Action.Builder(null, label, PendingIntent.getActivity(ctx, id * 10 + i + 1, v,
                    PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)).build())
            }
            nm.notify(id, b.build())
        } catch (_: Exception) {
            if (done) main.post { Toast.makeText(ctx, "$title: $text", Toast.LENGTH_LONG).show() }
        }
    }
}
