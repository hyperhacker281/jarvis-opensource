package org.selfhosted.jarvis

import android.app.Activity
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.util.TypedValue
import android.view.Gravity
import android.view.WindowManager
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView

/**
 * Typing fallback for the meeting assistant: only opened when Android refuses to give the floating window the
 * keyboard. A small box at the top of the screen; Send puts the question into the assistant and closes.
 * Kept out of screenshots / screen sharing with FLAG_SECURE (an activity window has no skip-screenshot option here).
 */
class TypeActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
        window.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_VISIBLE or WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE)
        window.setGravity(Gravity.TOP)
        fun dp(v: Float) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, resources.displayMetrics).toInt()
        val edit = EditText(this).apply {
            setText(intent.getStringExtra("draft") ?: ""); setSelection(text.length)
            hint = "Ask the AI…"; setTextColor(Color.WHITE); setHintTextColor(Color.argb(120, 255, 255, 255)); textSize = 16f
            minLines = 2; maxLines = 6; imeOptions = EditorInfo.IME_ACTION_SEND
            background = GradientDrawable().apply { cornerRadius = dp(10f).toFloat(); setColor(Color.argb(30, 255, 255, 255)) }
            setPadding(dp(10f), dp(8f), dp(10f), dp(8f))
        }
        fun done(sendIt: Boolean) { MeetPanel.typed(edit.text.toString(), sendIt); finish(); @Suppress("DEPRECATION") overridePendingTransition(0, 0) }
        edit.setOnEditorActionListener { _, id, _ -> if (id == EditorInfo.IME_ACTION_SEND) { done(true); true } else false }
        val send = TextView(this).apply {
            text = "Send"; textSize = 15f; setTextColor(Color.rgb(4, 18, 28)); gravity = Gravity.CENTER
            background = GradientDrawable().apply { cornerRadius = dp(10f).toFloat(); setColor(Color.rgb(100, 200, 255)) }
            setPadding(dp(16f), dp(10f), dp(16f), dp(10f)); setOnClickListener { done(true) }
        }
        val cancel = TextView(this).apply {
            text = "Cancel"; textSize = 15f; setTextColor(Color.WHITE); gravity = Gravity.CENTER
            setPadding(dp(16f), dp(10f), dp(16f), dp(10f)); setOnClickListener { done(false) }
        }
        val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.END; addView(cancel); addView(send) }
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(12f), dp(12f), dp(12f), dp(12f))
            background = GradientDrawable().apply { cornerRadius = dp(14f).toFloat(); setColor(Color.rgb(12, 16, 28)) }
            addView(TextView(this@TypeActivity).apply { text = "JARVIS · ASK THE AI"; textSize = 11f; setTextColor(Color.rgb(110, 215, 255)) })
            addView(edit, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(6f) })
            addView(row, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(8f) })
        })
        window.setLayout(resources.displayMetrics.widthPixels - dp(16f), WindowManager.LayoutParams.WRAP_CONTENT)
        edit.requestFocus()
    }
}
