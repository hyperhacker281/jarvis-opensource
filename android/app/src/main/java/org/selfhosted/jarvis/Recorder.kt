package org.selfhosted.jarvis

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * One utterance recorded natively for the page (voice ID setup): the WebView's own microphone gets silence while the
 * wake-word detector holds the mic, so the page asks the app instead. The caller frees the mic first (LinkService.earBusy).
 * Waits up to [waitMs] for speech, stops after 1.2 s of quiet (relative to the room's noise), at most 12 s. Blocking.
 */
object Recorder {
    @SuppressLint("MissingPermission")
    fun utterance(waitMs: Int = 8000): ByteArray? {
        val rate = 16_000
        val min = AudioRecord.getMinBufferSize(rate, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
        var rec: AudioRecord? = null
        for (attempt in 0 until 10) {               // the detector may still be letting go of the microphone
            rec = try { AudioRecord(MediaRecorder.AudioSource.VOICE_RECOGNITION, rate, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, maxOf(min, 6400)) } catch (_: Exception) { null }
            if (rec != null && rec.state == AudioRecord.STATE_INITIALIZED) break
            rec?.release(); rec = null
            Thread.sleep(120)
        }
        rec ?: return null
        val out = ByteArrayOutputStream()
        val buf = ShortArray(1600)                  // 100 ms
        var noise = Double.MAX_VALUE; var spoke = false; var quiet = 0; var t = 0; var sum = 0.0; var n = 0; var spokeAt = 0
        try {
            rec.startRecording()
            while (t < 140) {
                var got = 0
                while (got < buf.size) { val r = rec.read(buf, got, buf.size - got); if (r <= 0) break; got += r }
                t++
                var sq = 0.0
                for (v in buf) sq += v.toDouble() * v
                val rms = Math.sqrt(sq / buf.size)
                if (!spoke && t >= 2) noise = minOf(noise, rms)
                val floor = if (noise == Double.MAX_VALUE) 450.0 else noise
                val start = maxOf(450.0, floor * 2.5)
                val avg = if (n > 0) sum / n else start
                val loud = rms > (if (spoke) maxOf(350.0, floor * 1.6, avg * 0.3) else start)
                if (loud && t > 2) { if (!spoke) spokeAt = t; spoke = true; quiet = 0; sum += rms; n++ } else if (spoke) quiet++
                val bb = ByteBuffer.allocate(buf.size * 2).order(ByteOrder.LITTLE_ENDIAN)
                for (v in buf) bb.putShort(v)
                out.write(bb.array())
                if (spoke && quiet >= 12) break
                if (spoke && t - spokeAt >= 120) break
                if (!spoke && t * 100 >= waitMs) break
            }
        } finally { try { rec.stop() } catch (_: Exception) {}; rec.release() }
        if (!spoke) return null
        val pcm = out.toByteArray()
        val h = ByteBuffer.allocate(44).order(ByteOrder.LITTLE_ENDIAN)
        h.put("RIFF".toByteArray()).putInt(36 + pcm.size).put("WAVE".toByteArray()).put("fmt ".toByteArray()).putInt(16)
            .putShort(1).putShort(1).putInt(rate).putInt(rate * 2).putShort(2).putShort(16).put("data".toByteArray()).putInt(pcm.size)
        return h.array() + pcm
    }
}
