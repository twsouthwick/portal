package app.swick.digitalfortress.client

import android.app.Activity
import android.content.Context
import android.content.res.Configuration
import android.graphics.Color
import android.text.TextUtils
import android.view.ViewGroup
import android.webkit.WebView
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.OnBackPressedCallback
import androidx.annotation.Keep
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat

// Called only by the dedicated embedded activity, never the Digital Fortress activity.
@Keep
object EmbeddedFrame {
    // @spec CLIENT-063 CLIENT-064 CLIENT-065 CLIENT-066
    @JvmStatic
    fun attach(
        activity: Activity, webView: WebView, siteName: String,
        returnToDigitalFortress: () -> Unit = { activity.finish() },
    ): OnBackPressedCallback {
        val host = activity as AppCompatActivity
        val parent = webView.parent as ViewGroup
        val index = parent.indexOfChild(webView)
        val originalParams = webView.layoutParams
        val frame = DigitalFortressFrame(activity)
        val title = TextView(activity).apply {
            text = siteName
            textSize = 16f
            setSingleLine()
            ellipsize = TextUtils.TruncateAt.END
        }
        val actions = LinearLayout(activity)
        val back = Button(activity).apply { text = "Back" }
        val close = Button(activity).apply { text = "Return to Digital Fortress" }
        val header = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            val padding = (12 * resources.displayMetrics.density).toInt()
            setPadding(padding, padding, padding, padding)
            addView(title)
            actions.addView(back)
            actions.addView(close)
            addView(actions)
        }
        frame.addView(header)
        parent.removeView(webView)
        val content = android.widget.FrameLayout(activity)
        content.addView(webView, ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        frame.addView(content, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))
        parent.addView(frame, index, originalParams)
        frame.applyTheme()
        ViewCompat.setOnApplyWindowInsetsListener(frame) { view, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout())
            val keyboard = insets.getInsets(WindowInsetsCompat.Type.ime())
            view.setPadding(bars.left, bars.top, bars.right, maxOf(bars.bottom, keyboard.bottom))
            insets
        }
        ViewCompat.requestApplyInsets(frame)

        fun navigate(returnImmediately: Boolean) {
            try {
                if (!returnImmediately && webView.canGoBack()) webView.goBack()
                else returnToDigitalFortress()
            } catch (error: Exception) {
                android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded navigation failed", error)
                Toast.makeText(activity, "Could not return to Digital Fortress. Please try again.", Toast.LENGTH_LONG).show()
            }
        }
        back.setOnClickListener { navigate(false) }
        close.setOnClickListener { navigate(true) }
        val callback = object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() { navigate(false) }
        }
        host.onBackPressedDispatcher.addCallback(host, callback)
        return callback
    }

    private class DigitalFortressFrame(context: Context) : LinearLayout(context) {
        init { orientation = VERTICAL }

        fun applyTheme() {
            val dark = resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK == Configuration.UI_MODE_NIGHT_YES
            setBackgroundColor(Color.parseColor(if (dark) "#25282d" else "#faf8f5"))
            val foreground = Color.parseColor(if (dark) "#f3eee6" else "#292724")
            fun colorText(parent: ViewGroup) {
                for (i in 0 until parent.childCount) {
                    val child = parent.getChildAt(i)
                    if (child is TextView) child.setTextColor(foreground)
                    if (child is ViewGroup && child !is WebView) colorText(child)
                }
            }
            colorText(this)
        }

        override fun onConfigurationChanged(newConfig: Configuration) {
            super.onConfigurationChanged(newConfig)
            applyTheme()
        }
    }
}
