package app.swick.digitalfortress.client

import android.app.Activity
import android.content.Context
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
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
import java.net.URI

// Called only by the dedicated embedded activity, never the Digital Fortress activity.
@Keep
object EmbeddedFrame {
    // @spec CLIENT-055 CLIENT-063 CLIENT-064 CLIENT-065 CLIENT-066 CLIENT-087 CLIENT-088
    @JvmStatic
    fun attach(
        activity: Activity, webView: WebView, siteName: String,
        siteUrl: String = "", issuerOrigin: String = "",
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
        val breadcrumbs = TextView(activity).apply {
            tag = "embedded-breadcrumbs"
            textSize = 14f
            setSingleLine()
            ellipsize = TextUtils.TruncateAt.MIDDLE
            contentDescription = "Site path"
        }
        val back = Button(activity).apply { text = "Back" }
        val header = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            val padding = (12 * resources.displayMetrics.density).toInt()
            setPadding(padding, padding, padding, padding)
            addView(title)
            addView(breadcrumbs)
            addView(back)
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

        fun navigate() {
            try {
                if (webView.canGoBack()) webView.goBack()
                else returnToDigitalFortress()
            } catch (error: Exception) {
                android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded navigation failed", error)
                Toast.makeText(activity, "Could not return to Digital Fortress. Please try again.", Toast.LENGTH_LONG).show()
            }
        }
        back.setOnClickListener { navigate() }
        val callback = object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() { navigate() }
        }
        host.onBackPressedDispatcher.addCallback(host, callback)
        updateBreadcrumbs(webView, webView.url.orEmpty(), siteUrl, issuerOrigin)
        return callback
    }

    // @spec CLIENT-087 CLIENT-088
    @JvmStatic
    fun updateBreadcrumbs(webView: WebView, url: String, siteUrl: String, issuerOrigin: String) {
        val frame = webView.parent?.parent as? DigitalFortressFrame ?: return
        val breadcrumb = frame.findViewWithTag<TextView>("embedded-breadcrumbs") ?: return
        val siteOrigin = origin(siteUrl)
        val currentOrigin = origin(url)
        val issuer = origin(issuerOrigin)
        val segments = when {
            currentOrigin == null || siteOrigin == null -> emptyList()
            currentOrigin == issuer && currentOrigin != siteOrigin -> listOf("Sign in")
            currentOrigin != siteOrigin -> emptyList()
            else -> {
                val path = try { URI(url).rawPath.orEmpty() } catch (_: Exception) { "" }
                path.split('/').filter { it.isNotEmpty() }.map { segment ->
                    val points = segment.codePoints().toArray()
                    if (points.size > 40) String(points, 0, 39) + "…" else segment
                }.let { values ->
                    if (values.size > 4) values.take(2) + "…" + values.last() else values
                }
            }
        }
        breadcrumb.text = segments.joinToString(" › ")
        breadcrumb.contentDescription =
            if (segments.isEmpty()) "Site path" else "Site path: ${segments.joinToString(", ")}"
    }

    private fun origin(value: String): String? {
        val uri = try { URI(value) } catch (_: Exception) { return null }
        val scheme = uri.scheme?.lowercase() ?: return null
        val host = uri.host?.lowercase() ?: return null
        if (uri.rawUserInfo != null || (scheme != "https" && scheme != "http")) return null
        val port = if (uri.port == -1) (if (scheme == "https") 443 else 80) else uri.port
        if (port !in 0..65535) return null
        return "$scheme://$host:$port"
    }

    private class DigitalFortressFrame(context: Context) : LinearLayout(context) {
        init { orientation = VERTICAL }

        fun applyTheme() {
            val dark = resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK == Configuration.UI_MODE_NIGHT_YES
            setBackgroundColor(Color.parseColor(if (dark) "#292929" else "#ffffff"))
            val foreground = Color.parseColor(if (dark) "#ffffff" else "#242424")
            val buttonFill = Color.parseColor(if (dark) "#1f1f1f" else "#f0f0f0")
            val border = Color.parseColor(if (dark) "#adadad" else "#616161")
            val focus = Color.parseColor(if (dark) "#96c6fa" else "#0f6cbd")
            val ripple = Color.parseColor(if (dark) "#5a5a5a" else "#d1d1d1")
            val density = resources.displayMetrics.density
            fun colorText(parent: ViewGroup) {
                for (i in 0 until parent.childCount) {
                    val child = parent.getChildAt(i)
                    if (child is TextView) child.setTextColor(foreground)
                    if (child is Button) {
                        val padding = intArrayOf(child.paddingLeft, child.paddingTop, child.paddingRight, child.paddingBottom)
                        val shape = GradientDrawable().apply {
                            setColor(buttonFill)
                            cornerRadius = 4 * density
                            setStroke((2 * density).toInt().coerceAtLeast(1), ColorStateList(
                                arrayOf(intArrayOf(android.R.attr.state_focused), intArrayOf()),
                                intArrayOf(focus, border),
                            ))
                        }
                        child.background = RippleDrawable(ColorStateList.valueOf(ripple), shape, null)
                        child.backgroundTintList = null
                        child.setPadding(padding[0], padding[1], padding[2], padding[3])
                    }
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
