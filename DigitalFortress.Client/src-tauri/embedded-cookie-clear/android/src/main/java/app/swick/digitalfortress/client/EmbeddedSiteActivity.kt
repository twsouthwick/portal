package app.swick.digitalfortress.client

import android.app.Activity
import android.content.Intent
import android.graphics.Bitmap
import android.os.Bundle
import android.os.Message
import android.webkit.CookieManager
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.Toast
import androidx.activity.OnBackPressedCallback
import androidx.appcompat.app.AppCompatActivity
import java.io.ByteArrayInputStream
import java.lang.ref.WeakReference
import java.net.URI
import java.util.UUID

// @spec CLIENT-051 CLIENT-064 CLIENT-065 CLIENT-066 CLIENT-070
class EmbeddedSiteActivity : AppCompatActivity() {
    private var siteView: WebView? = null
    private var backCallback: OnBackPressedCallback? = null
    private val popups = mutableSetOf<WebView>()

    override fun onCreate(savedInstanceState: Bundle?) {
        setTheme(androidx.appcompat.R.style.Theme_AppCompat_DayNight_NoActionBar)
        super.onCreate(savedInstanceState)
        val request = pending?.takeIf { it.id == intent.getStringExtra("requestId") }
        if (savedInstanceState == null && request == null) {
            finish()
            return
        }
        try {
            val siteUrl = requireNotNull(intent.getStringExtra("siteUrl"))
            val issuer = requireNotNull(intent.getStringExtra("issuerOrigin"))
            val name = requireNotNull(intent.getStringExtra("siteName"))
            val siteOrigin = requireNotNull(origin(siteUrl))
            val issuerOrigin = requireNotNull(origin(issuer))
            val view = WebView(this)
            siteView = view
            view.settings.javaScriptEnabled = true
            view.settings.domStorageEnabled = true
            view.settings.allowFileAccess = false
            view.settings.allowContentAccess = false
            view.settings.setSupportMultipleWindows(true)
            view.webViewClient = object : WebViewClient() {
                override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean =
                    navigate(request.url.toString(), request.isForMainFrame)

                @Deprecated("Used by older Android WebViews")
                override fun shouldOverrideUrlLoading(view: WebView, url: String): Boolean =
                    navigate(url, true)

                private fun allowed(url: String): Boolean {
                    val target = origin(url)
                    return target != null && (target == siteOrigin || target == issuerOrigin)
                }

                private fun navigate(url: String, mainFrame: Boolean): Boolean {
                    if (!mainFrame || allowed(url)) return false
                    openExternal(url)
                    return true
                }

                // shouldOverrideUrlLoading is not called for POST navigations, so block
                // disallowed main-frame loads before any remote content is fetched.
                override fun shouldInterceptRequest(view: WebView, request: WebResourceRequest): WebResourceResponse? {
                    if (!request.isForMainFrame || allowed(request.url.toString())) return null
                    return WebResourceResponse("text/plain", "utf-8", 403, "Forbidden", emptyMap(), ByteArrayInputStream(ByteArray(0)))
                }

                // @spec CLIENT-095 CLIENT-096
                override fun onPageStarted(view: WebView, url: String, favicon: Bitmap?) {
                    if (allowed(url)) {
                        EmbeddedFrame.loadStarted(view, url)
                        return
                    }
                    view.stopLoading()
                    EmbeddedFrame.loadFinished(view)
                    if (!EmbeddedFrame.isHomePending(view) && view.canGoBack()) view.goBack()
                    Toast.makeText(this@EmbeddedSiteActivity, "Blocked navigation outside this site.", Toast.LENGTH_LONG).show()
                }

                override fun onPageFinished(view: WebView, url: String) {
                    EmbeddedFrame.loadFinished(view, url)
                    EmbeddedFrame.updateTitle(view, url, view.title)
                }

                // @spec CLIENT-087
                override fun doUpdateVisitedHistory(view: WebView, url: String, isReload: Boolean) {
                    EmbeddedFrame.updateTitle(view, url, null)
                }
            }
            view.webChromeClient = object : WebChromeClient() {
                // @spec CLIENT-087
                override fun onReceivedTitle(view: WebView, title: String?) {
                    EmbeddedFrame.updateTitle(view, null, title)
                }

                override fun onCreateWindow(view: WebView, dialog: Boolean, gesture: Boolean, result: Message): Boolean {
                    val popup = WebView(this@EmbeddedSiteActivity)
                    popups.add(popup)
                    popup.webViewClient = object : WebViewClient() {
                        override fun onPageStarted(view: WebView, url: String, favicon: Bitmap?) {
                            if (url == "about:blank") return
                            openExternal(url)
                            popups.remove(view)
                            view.stopLoading()
                            view.destroy()
                        }
                    }
                    (result.obj as WebView.WebViewTransport).webView = popup
                    result.sendToTarget()
                    return true
                }
            }
            setContentView(view)
            backCallback = EmbeddedFrame.attach(this, view, name, siteUrl, issuer) { close() }
            active = WeakReference(this)
            view.loadUrl(siteUrl)
            if (request != null) {
                pending = null
                request.opened()
            }
        } catch (error: Exception) {
            android.util.Log.e("DigitalFortressEmbedded", "Could not open embedded site", error)
            val message = "Could not open the embedded site. Please try again."
            if (request != null) {
                pending = null
                request.failed(message)
            } else {
                Toast.makeText(this, message, Toast.LENGTH_LONG).show()
            }
            release()
            finish()
        }
    }

    private fun openExternal(url: String) {
        if (origin(url) == null) return
        val uri = android.net.Uri.parse(url)
        try {
            startActivity(Intent(Intent.ACTION_VIEW, uri).addCategory(Intent.CATEGORY_BROWSABLE))
        } catch (error: Exception) {
            android.util.Log.e("DigitalFortressEmbedded", "Could not open external link", error)
            Toast.makeText(this, "Could not open the link in the system browser.", Toast.LENGTH_LONG).show()
        }
    }

    private fun release() {
        backCallback?.remove()
        backCallback = null
        for (popup in popups) {
            popup.stopLoading()
            popup.destroy()
        }
        popups.clear()
        siteView?.let { view ->
            view.stopLoading()
            (view.parent as? android.view.ViewGroup)?.removeView(view)
            view.destroy()
        }
        siteView = null
        if (active?.get() === this) active = null
    }

    override fun onPause() {
        siteView?.onPause()
        // @spec CLIENT-105
        CookieManager.getInstance().flush()
        super.onPause()
    }

    override fun onResume() {
        super.onResume()
        siteView?.onResume()
    }

    override fun onDestroy() {
        release()
        super.onDestroy()
    }

    companion object {
        private data class OpenRequest(val id: String, val opened: () -> Unit, val failed: (String) -> Unit)
        private var pending: OpenRequest? = null
        private var active: WeakReference<EmbeddedSiteActivity>? = null

        private fun origin(value: String): String? {
            val uri = try { URI(value) } catch (_: java.net.URISyntaxException) { return null }
            val scheme = uri.scheme?.lowercase() ?: return null
            val host = uri.host?.lowercase() ?: return null
            if (uri.rawUserInfo != null || (scheme != "https" && scheme != "http")) return null
            val port = if (uri.port == -1) (if (scheme == "https") 443 else 80) else uri.port
            if (port !in 0..65535) return null
            return "$scheme://$host:$port"
        }

        fun open(
            portal: Activity, url: String, issuerOrigin: String, siteName: String,
            opened: () -> Unit, failed: (String) -> Unit,
        ) {
            if (!url.startsWith("https://") || origin(url) == null || origin(issuerOrigin) == null) {
                failed("The embedded site or identity provider URL is invalid.")
                return
            }
            close()
            val request = OpenRequest(UUID.randomUUID().toString(), opened, failed)
            pending = request
            try {
                portal.startActivity(Intent(portal, EmbeddedSiteActivity::class.java)
                    .putExtra("requestId", request.id)
                    .putExtra("siteUrl", url)
                    .putExtra("issuerOrigin", issuerOrigin)
                    .putExtra("siteName", siteName))
            } catch (error: Exception) {
                android.util.Log.e("DigitalFortressEmbedded", "Could not start embedded activity", error)
                pending = null
                failed("Could not open the embedded site. Please try again.")
            }
        }

        // @spec CLIENT-053 CLIENT-065 CLIENT-070
        fun close() {
            pending?.let {
                pending = null
                it.failed("Opening the embedded site was cancelled.")
            }
            active?.get()?.let {
                it.release()
                it.finish()
            }
        }

        // @spec CLIENT-122
        fun home(siteUrl: String) {
            val activity = active?.get() ?: error("No embedded site is open.")
            require(activity.intent.getStringExtra("siteUrl") == siteUrl) {
                "The requested home URL does not match the active embedded site."
            }
            val view = activity.siteView ?: error("No embedded site is open.")
            EmbeddedFrame.home(view, siteUrl)
        }
    }
}
