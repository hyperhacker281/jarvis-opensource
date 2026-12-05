package org.selfhosted.jarvis

import android.app.Activity
import android.content.Intent
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.util.Base64
import android.widget.Toast
import org.json.JSONObject
import kotlin.concurrent.thread

/** Share sheet target "Jarvis: make resume": a job link or text (any browser / app) or a screenshot of a job ad. */
class ShareActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val i = intent
        val text = i?.getStringExtra(Intent.EXTRA_TEXT)?.trim().orEmpty()
        val subject = i?.getStringExtra(Intent.EXTRA_SUBJECT)?.trim().orEmpty()
        val stream: Uri? = if (Build.VERSION.SDK_INT >= 33) i?.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
            else @Suppress("DEPRECATION") i?.getParcelableExtra<Uri>(Intent.EXTRA_STREAM)
        val app = try { referrer?.host ?: "" } catch (_: Exception) { "" }
        val type = i?.type ?: ""
        if (text.isEmpty() && stream == null) { Toast.makeText(this, "Nothing to make a resume from.", Toast.LENGTH_SHORT).show(); finish(); return }
        val ctx = applicationContext
        thread(name = "share-resume", isDaemon = true) {
            val body = JSONObject()
            if (app.isNotBlank()) body.put("app", app)
            if (subject.isNotBlank()) body.put("title", subject)
            if (text.isNotEmpty()) {
                // "Job title at Company https://…" / a bare link / the job text itself
                val url = Regex("https?://\\S+").find(text)?.value?.trimEnd(')', '.', ',', '"', '\'')
                if (url != null) body.put("url", url)
                val rest = if (url != null) text.replace(url, "").trim() else text
                if (rest.length > 300) body.put("selected", rest) else if (rest.isNotBlank()) body.put("title", listOf(subject, rest).filter { it.isNotBlank() }.joinToString(" · "))
            }
            if (stream != null && (type.startsWith("image/") || type.isEmpty() || type == "*/*")) {
                try {
                    val bmp = contentResolver.openInputStream(stream)?.use { BitmapFactory.decodeStream(it) }
                    if (bmp != null) { body.put("image", Base64.encodeToString(Shot.jpeg(bmp, 1800, 82), Base64.NO_WRAP)); bmp.recycle() }
                } catch (_: Exception) {}
            }
            runOnUiThread {
                if (!body.has("url") && !body.has("selected") && !body.has("image") && !body.has("title")) {
                    Toast.makeText(ctx, "Jarvis couldn't read what was shared.", Toast.LENGTH_LONG).show()
                } else {
                    if (!body.has("url") && !body.has("selected") && !body.has("image")) body.put("text", body.optString("title"))
                    Toast.makeText(ctx, "Jarvis is making a resume for this job…", Toast.LENGTH_SHORT).show()
                    ResumeJob.start(ctx, body)
                }
                finish()
            }
        }
    }
}
