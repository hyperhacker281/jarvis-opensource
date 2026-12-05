package org.selfhosted.jarvis

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/** Starts the background link again after a reboot or an app update. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(ctx: Context, intent: Intent) {
        if (Prefs.link(ctx)) LinkService.start(ctx)
    }
}
