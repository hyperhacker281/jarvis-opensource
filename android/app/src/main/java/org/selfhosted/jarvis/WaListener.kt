package org.selfhosted.jarvis

import android.app.Notification
import android.app.PendingIntent
import android.app.RemoteInput
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.os.Bundle
import android.provider.Settings
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import org.json.JSONArray
import org.json.JSONObject

/**
 * WhatsApp through its notifications (needs "Notification access" for Jarvis, asked once):
 * keeps the recent messages for "read my WhatsApp", and the notification's own Reply action, so Jarvis can answer in
 * that chat without opening WhatsApp. Nothing leaves the phone except what the owner asks Jarvis to read out.
 */
class WaListener : NotificationListenerService() {
    data class Msg(val chat: String, val sender: String, val text: String, val at: Long)

    companion object {
        private val PKGS = setOf("com.whatsapp", "com.whatsapp.w4b")
        private val msgs = ArrayDeque<Msg>()
        private val replies = LinkedHashMap<String, Pair<String, Notification.Action>>()   // lower-case chat -> (chat, reply)
        @Volatile var connected = false

        fun enabled(ctx: Context): Boolean {
            val on = Settings.Secure.getString(ctx.contentResolver, "enabled_notification_listeners") ?: return false
            return on.contains(ComponentName(ctx, WaListener::class.java).flattenToString())
        }

        fun settingsIntent(): Intent = Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)

        private fun norm(s: String) = s.lowercase().replace(Regex("[^\\p{L}\\p{N} ]"), "").trim()

        /** The chat that best matches a spoken name ("rahul" -> "Rahul Sharma", "family" -> "Family ❤️"). */
        private fun <T> best(name: String, keys: Collection<String>, value: (String) -> T): T? {
            val n = norm(name); if (n.isEmpty()) return null
            val k = keys.firstOrNull { norm(it) == n } ?: keys.firstOrNull { norm(it).startsWith(n) || n.startsWith(norm(it)) }
                ?: keys.firstOrNull { norm(it).split(" ").any { w -> w.isNotEmpty() && (w == n || n.split(" ").contains(w)) } }
            return k?.let(value)
        }

        /** Newest last; [chat] filters by a spoken name. */
        fun read(chat: String, limit: Int): JSONArray {
            val list = synchronized(msgs) { msgs.toList() }
            val pick = if (chat.isBlank()) list else {
                val c = best(chat, list.map { it.chat }.distinct()) { it } ?: return JSONArray()
                list.filter { it.chat == c }
            }
            val out = JSONArray()
            pick.takeLast(limit.coerceIn(1, 30)).forEach { out.put(JSONObject().put("chat", it.chat).put("sender", it.sender).put("text", it.text).put("at", it.at)) }
            return out
        }

        /** Reply in an existing chat through its notification. Returns the chat name, or null when there is no such chat. */
        fun reply(ctx: Context, to: String, text: String): String? {
            val hit = synchronized(replies) { best(to, replies.keys.toList()) { replies[it] } } ?: return null
            val (chat, action) = hit
            val inputs = action.remoteInputs ?: return null
            val data = Bundle().apply { inputs.forEach { putCharSequence(it.resultKey, text) } }
            val fill = Intent()
            RemoteInput.addResultsToIntent(inputs, fill, data)
            action.actionIntent.send(ctx, 0, fill)
            synchronized(msgs) { msgs.addLast(Msg(chat, "You", text, System.currentTimeMillis())); while (msgs.size > 150) msgs.removeFirst() }
            return chat
        }
    }

    override fun onListenerConnected() {
        connected = true
        try { activeNotifications?.forEach { take(it) } } catch (_: Exception) {}
    }

    override fun onListenerDisconnected() { connected = false }

    override fun onNotificationPosted(sbn: StatusBarNotification) = take(sbn)

    private fun take(sbn: StatusBarNotification) {
        if (sbn.packageName !in PKGS) return
        val n = sbn.notification
        if (n.flags and Notification.FLAG_GROUP_SUMMARY != 0) return
        val ex = n.extras
        val chat = (ex.getCharSequence(Notification.EXTRA_CONVERSATION_TITLE) ?: ex.getCharSequence(Notification.EXTRA_TITLE))?.toString()
            ?.replace(Regex("\\s*\\(\\d+ (new )?messages?\\)$"), "")?.trim() ?: return
        if (chat.equals("WhatsApp", true)) return              // "3 new messages", backups, calls in progress...
        val got = mutableListOf<Msg>()
        val arr = ex.getParcelableArray(Notification.EXTRA_MESSAGES)
        if (arr != null) {
            for (m in Notification.MessagingStyle.Message.getMessagesFromBundleArray(arr)) {
                val t = m.text?.toString() ?: continue
                got += Msg(chat, m.senderPerson?.name?.toString() ?: chat, t, m.timestamp)
            }
        } else ex.getCharSequence(Notification.EXTRA_TEXT)?.toString()?.let { got += Msg(chat, chat, it, sbn.postTime) }
        synchronized(msgs) {
            for (m in got) if (msgs.none { it.chat == m.chat && it.text == m.text && it.at == m.at }) msgs.addLast(m)
            while (msgs.size > 150) msgs.removeFirst()
        }
        n.actions?.firstOrNull { a -> a.remoteInputs?.isNotEmpty() == true }?.let { a ->
            synchronized(replies) { replies.remove(chat.lowercase()); replies[chat.lowercase()] = chat to a; while (replies.size > 40) replies.remove(replies.keys.first()) }
        }
    }
}
