package app.swick.digitalfortress.client

import android.app.Activity
import android.content.Intent
import android.graphics.Bitmap
import android.os.Bundle
import android.os.Message
import android.view.View
import android.view.ViewGroup
import android.webkit.CookieManager
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.Toast
import android.widget.FrameLayout
import androidx.activity.OnBackPressedCallback
import androidx.appcompat.app.AppCompatActivity
import java.io.ByteArrayInputStream
import java.lang.ref.WeakReference
import java.net.URI
import java.util.UUID

data class TabInfo(val id: String, val siteName: String)
data class TabSnapshot(
    val tabs: List<TabInfo>, val selectedId: String?,
    val closeAllRevision: Long = 0, val viewerVisible: Boolean = false,
)

// @spec CLIENT-051 CLIENT-064 CLIENT-065 CLIENT-066 CLIENT-125 CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-129 CLIENT-132 CLIENT-133
class EmbeddedSiteActivity : AppCompatActivity() {
    private class Tab(
        val id: String, val name: String, val url: String, val view: WebView,
        val popups: MutableSet<WebView>,
    ) {
        lateinit var frame: View
        lateinit var back: OnBackPressedCallback

        fun removeControls(content: FrameLayout) {
            if (this::back.isInitialized) back.remove()
            if (this::frame.isInitialized) content.removeView(frame)
        }
    }

    private val openTabs = linkedMapOf<String, Tab>()
    private var selectedId: String? = null
    private var viewerVisible = false
    private lateinit var content: FrameLayout
    private var portal: WeakReference<Activity>? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        setTheme(androidx.appcompat.R.style.Theme_AppCompat_DayNight_NoActionBar)
        super.onCreate(savedInstanceState)
        val request = pending.firstOrNull()?.takeIf { pendingLaunchId == intent.getStringExtra("requestId") }
        if (request == null) {
            finish()
            return
        }
        content = FrameLayout(this)
        setContentView(content)
        portal = request.portal
        pendingLaunchId = null
        active = WeakReference(this)
        while (pending.isNotEmpty() && !isFinishing) {
            val next = pending.removeAt(0)
            completeOpen(next)
        }
        if (openTabs.isEmpty()) {
            active = null
            finish()
        }
    }

    private fun completeOpen(request: OpenRequest) {
        try {
            addTab(request.siteId, request.url, request.issuer, request.name)
            request.opened()
        } catch (error: Exception) {
            android.util.Log.e("DigitalFortressEmbedded", "Could not open embedded tab", error)
            request.failed("Could not open the embedded site. Please try again.")
        }
    }

    // @spec CLIENT-125 CLIENT-126 CLIENT-133
    private fun addTab(id: String, siteUrl: String, issuer: String, name: String) {
        if (openTabs.containsKey(id)) {
            select(id)
            return
        }
        var created: Tab? = null
        val previousSelection = selectedId
        try {
            val siteOrigin = requireNotNull(origin(siteUrl))
            val issuerOrigin = requireNotNull(origin(issuer))
            val view = WebView(this)
            val popups = mutableSetOf<WebView>()
            val tab = Tab(id, name, siteUrl, view, popups)
            created = tab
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
            content.addView(view, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
            tab.back = EmbeddedFrame.attach(
                this, view, name, siteUrl, issuer,
                returnToDigitalFortress = { showCatalog() },
                closeTab = { closeTab(id) }, closeAllTabs = { close() },
            )
            tab.frame = view.parent.parent as View
            view.loadUrl(siteUrl)
            openTabs[id] = tab
            select(id)
        } catch (error: Exception) {
            created?.let { tab ->
                openTabs.remove(id)
                try {
                    tab.popups.toList().forEach { destroyView(it) }
                    tab.popups.clear()
                    destroyView(tab.view)
                    tab.removeControls(content)
                } catch (cleanup: Exception) {
                    error.addSuppressed(cleanup)
                }
            }
            selectedId = previousSelection
            previousSelection?.takeIf { openTabs.containsKey(it) }?.let { select(it) }
            throw error
        }
    }

    private fun select(id: String) {
        require(openTabs.containsKey(id)) { "This website tab is no longer open." }
        selectedId = id
        openTabs.values.forEach { tab ->
            val selected = tab.id == id
            tab.frame.visibility = if (selected) View.VISIBLE else View.GONE
            tab.back.isEnabled = selected
            if (selected && lifecycle.currentState.isAtLeast(androidx.lifecycle.Lifecycle.State.RESUMED)) tab.view.onResume()
            else tab.view.onPause()
        }
        refreshTabs()
    }

    private fun refreshTabs() {
        val info = openTabs.values.map { TabInfo(it.id, it.name) }
        openTabs.values.forEach { tab ->
            EmbeddedFrame.updateTabs(tab.view, info, selectedId, { select(it) }, { closeTab(it) })
        }
    }

    private fun bringToFront(from: Activity) {
        from.startActivity(Intent(from, EmbeddedSiteActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_REORDER_TO_FRONT or Intent.FLAG_ACTIVITY_SINGLE_TOP))
    }

    // @spec CLIENT-127
    private fun returnToCatalog() {
        val original = portal?.get()?.takeUnless { it.isFinishing || it.isDestroyed }
            ?: error("The original Digital Fortress catalog is unavailable.")
        startActivity(Intent(this, original.javaClass)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_REORDER_TO_FRONT or Intent.FLAG_ACTIVITY_SINGLE_TOP))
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

    private fun destroyView(view: WebView) {
        val parent = view.parent as? ViewGroup
        val index = parent?.indexOfChild(view) ?: -1
        val params = view.layoutParams
        view.stopLoading()
        parent?.removeView(view)
        try {
            view.destroy()
        } catch (error: Exception) {
            if (parent != null && index >= 0) parent.addView(view, index, params)
            throw error
        }
    }

    private fun release(tab: Tab) {
        for (popup in tab.popups.toList()) {
            destroyView(popup)
            tab.popups.remove(popup)
        }
        destroyView(tab.view)
        tab.removeControls(content)
    }

    // @spec CLIENT-128
    private fun removeTab(id: String) {
        val ids = openTabs.keys.toList()
        val tab = openTabs[id] ?: error("This website tab is no longer open.")
        val neighbor = ids.getOrNull(ids.indexOf(id) + 1) ?: ids.getOrNull(ids.indexOf(id) - 1)
        if (openTabs.size == 1) returnToCatalog()
        release(tab)
        openTabs.remove(id)
        if (openTabs.isEmpty()) {
            selectedId = null
            if (active?.get() === this) active = null
            finish()
        } else if (selectedId == id) {
            select(requireNotNull(neighbor))
        } else {
            refreshTabs()
        }
    }

    // @spec CLIENT-129 CLIENT-132
    private fun removeAllTabs() {
        returnToCatalog()
        var failure: Exception? = null
        openTabs.values.toList().forEach { tab ->
            try {
                release(tab)
                openTabs.remove(tab.id)
            } catch (error: Exception) {
                if (failure == null) failure = error else failure!!.addSuppressed(error)
            }
        }
        if (openTabs.isEmpty()) {
            selectedId = null
            if (active?.get() === this) active = null
            finish()
        } else {
            select(selectedId?.takeIf { openTabs.containsKey(it) } ?: openTabs.keys.first())
        }
        failure?.let { throw it }
    }

    // @spec CLIENT-127 CLIENT-131
    override fun onPause() {
        viewerVisible = false
        openTabs.values.forEach { it.view.onPause() }
        // @spec CLIENT-105
        CookieManager.getInstance().flush()
        super.onPause()
    }

    // @spec CLIENT-127 CLIENT-131
    override fun onResume() {
        super.onResume()
        viewerVisible = true
        openTabs[selectedId]?.view?.onResume()
    }

    override fun onDestroy() {
        openTabs.values.toList().forEach { tab ->
            try {
                release(tab)
            } catch (error: Exception) {
                android.util.Log.e("DigitalFortressEmbedded", "Could not release destroyed activity tab", error)
            }
        }
        openTabs.clear()
        selectedId = null
        viewerVisible = false
        portal = null
        if (active?.get() === this) active = null
        super.onDestroy()
    }

    companion object {
        private data class OpenRequest(
            val requestId: String, val siteId: String, val url: String, val issuer: String, val name: String,
            val portal: WeakReference<Activity>, val opened: () -> Unit, val failed: (String) -> Unit,
        )
        private val pending = mutableListOf<OpenRequest>()
        private var pendingLaunchId: String? = null
        private var active: WeakReference<EmbeddedSiteActivity>? = null
        private var closeAllRevision = 0L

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
            openTab(portal, "legacy:${UUID.randomUUID()}", url, issuerOrigin, siteName, opened, failed)
        }

        // @spec CLIENT-125 CLIENT-133
        fun openTab(
            portal: Activity, siteId: String, url: String, issuerOrigin: String, siteName: String,
            opened: () -> Unit, failed: (String) -> Unit,
        ) {
            if (siteId.isBlank() || !url.startsWith("https://") || origin(url) == null || origin(issuerOrigin) == null) {
                failed("The embedded site or identity provider URL is invalid.")
                return
            }
            val request = OpenRequest(UUID.randomUUID().toString(), siteId, url, issuerOrigin, siteName,
                WeakReference(portal), opened, failed)
            active?.get()?.takeUnless { it.isFinishing || it.isDestroyed }?.let { activity ->
                try {
                    activity.bringToFront(portal)
                    activity.completeOpen(request)
                } catch (error: Exception) {
                    android.util.Log.e("DigitalFortressEmbedded", "Could not show embedded activity", error)
                    failed("Could not show the embedded website tabs. Please try again.")
                }
                return
            }
            pending.add(request)
            if (pendingLaunchId != null) return
            pendingLaunchId = request.requestId
            try {
                portal.startActivity(Intent(portal, EmbeddedSiteActivity::class.java)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                    .putExtra("requestId", request.requestId))
            } catch (error: Exception) {
                android.util.Log.e("DigitalFortressEmbedded", "Could not start embedded activity", error)
                val cancelled = pending.toList()
                pending.clear()
                pendingLaunchId = null
                cancelled.forEach { it.failed("Could not open the embedded site. Please try again.") }
            }
        }

        // @spec CLIENT-053 CLIENT-129 CLIENT-130 CLIENT-132
        fun close() {
            // Cancel restoration even when releasing a live WebView fails.
            closeAllRevision = Math.incrementExact(closeAllRevision)
            val cancelled = pending.toList()
            pending.clear()
            pendingLaunchId = null
            cancelled.forEach { it.failed("Opening the embedded site was cancelled.") }
            active?.get()?.removeAllTabs()
        }

        // @spec CLIENT-126 CLIENT-127 CLIENT-130 CLIENT-131 CLIENT-133
        fun tabs(): TabSnapshot {
            val activity = active?.get() ?: return TabSnapshot(emptyList(), null, closeAllRevision)
            return TabSnapshot(activity.openTabs.values.map { TabInfo(it.id, it.name) }, activity.selectedId,
                closeAllRevision, activity.viewerVisible)
        }

        // @spec CLIENT-125 CLIENT-126 CLIENT-128 CLIENT-131
        fun reorderTabs(ids: List<String>) {
            val activity = active?.get() ?: return
            val ordered = linkedMapOf<String, Tab>()
            ids.forEach { id -> activity.openTabs[id]?.let { ordered[id] = it } }
            activity.openTabs.forEach { (id, tab) -> ordered.putIfAbsent(id, tab) }
            activity.openTabs.clear()
            activity.openTabs.putAll(ordered)
            activity.refreshTabs()
        }

        // @spec CLIENT-126 CLIENT-133
        fun selectTab(portal: Activity, siteId: String) {
            val activity = active?.get() ?: error("No website tabs are open.")
            require(activity.openTabs.containsKey(siteId)) { "This website tab is no longer open." }
            activity.bringToFront(portal)
            activity.select(siteId)
        }

        // @spec CLIENT-128 CLIENT-133
        fun closeTab(siteId: String) {
            val cancelled = pending.filter { it.siteId == siteId }
            pending.removeAll(cancelled.toSet())
            if (pending.isEmpty()) pendingLaunchId = null
            cancelled.forEach { it.failed("Opening the embedded site was cancelled.") }
            val activity = active?.get()
            if (activity?.openTabs?.containsKey(siteId) == true) activity.removeTab(siteId)
            else require(cancelled.isNotEmpty()) { "This website tab is no longer open." }
        }

        // @spec CLIENT-127
        fun showCatalog() {
            active?.get()?.returnToCatalog()
        }

        // @spec CLIENT-122 CLIENT-127
        fun home(siteUrl: String) {
            val activity = active?.get() ?: error("No embedded site is open.")
            val tab = activity.openTabs[activity.selectedId] ?: error("No embedded site is open.")
            require(tab.url == siteUrl) {
                "The requested home URL does not match the active embedded site."
            }
            EmbeddedFrame.home(tab.view, siteUrl)
        }
    }
}
