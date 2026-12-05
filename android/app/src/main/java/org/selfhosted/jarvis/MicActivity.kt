package org.selfhosted.jarvis

import android.app.Activity
import android.os.Bundle

/**
 * Invisible, closes at once. Android lets an app turn on its microphone foreground service only while it is in
 * front; after an update or a restart Jarvis runs in the background, and the speech recogniser then refuses call
 * translation ("insufficient permissions"). Opening this for a moment (allowed: Jarvis may draw over other apps)
 * puts Jarvis in front long enough to switch the microphone type on; it stays on afterwards.
 */
class MicActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        LinkService.instance?.goForeground(force = true)
        CallTranslate.log("mic access " + if (LinkService.instance?.micOn == true) "on" else "still off")
        finish()
        @Suppress("DEPRECATION") overridePendingTransition(0, 0)
    }
}
