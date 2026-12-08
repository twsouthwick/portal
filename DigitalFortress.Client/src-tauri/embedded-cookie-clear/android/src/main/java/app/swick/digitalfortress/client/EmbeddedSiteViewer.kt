package app.swick.digitalfortress.client

import android.app.Activity
import android.content.Intent
import android.graphics.Bitmap
import android.os.Handler
import android.os.Looper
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
import androidx.appcompat.app.AppCompatActivity
import androidx.lifecycle.DefaultLifecycleObserver
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleOwner
import app.tauri.plugin.Channel
import java.io.ByteArrayInputStream
import java.lang.ref.WeakReference
import java.net.URI
import java.util.UUID

data class TabInfo(val id: String, val siteName: String)
data class TabSnapshot(
    val tabs: List<TabInfo>, val selectedId: String?,
    val closeAllRevision: Long = 0, val viewerVisible: Boolean = false,
    /** Asks the catalog to open its tab overview (CLIENT-145); only set on switcher notifications. */
    val overviewRequested: Boolean = false,
)

// @spec CLIENT-051 CLIENT-064 CLIENT-125 CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-129 CLIENT-132 CLIENT-133 CLIENT-135
class EmbeddedSiteViewer private constructor(private val activity: AppCompatActivity) : DefaultLifecycleObserver {
    private class Tab(
        val id: String, val name: String, val url: String, val view: WebView,
        val popups: MutableSet<WebView>,
    ) {
        lateinit var frame: EmbeddedFrame.SiteFrame

        fun removeControls() {
            if (this::frame.isInitialized) frame.detach()
        }
    }

    private val openTabs = linkedMapOf<String, Tab>()
    private var selectedId: String? = null
    private var viewerVisible = false
    private val parent = activity.findViewById<ViewGroup>(android.R.id.content)
    private val catalogViews = (0 until parent.childCount).map { parent.getChildAt(it).let { view -> view to view.visibility } }
    private val content = FrameLayout(activity).apply {
        tag = "embedded-viewer"
        visibility = View.GONE
    }
    private val overview = TabOverview(activity, { showCatalog() }, { userMutation { close() } })

    init {
        parent.addView(content, ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        activity.lifecycle.addObserver(this)
    }

    // @spec CLIENT-125 CLIENT-126 CLIENT-133
    private fun addTab(id: String, siteUrl: String, issuer: String, name: String) {
        if (openTabs.containsKey(id)) {
            select(id)
            return
        }
        var created: Tab? = null
        val previousSelection = selectedId
        val previousRetainedSelection = retainedSelectedId
        val previouslyRetained = retained.containsKey(id)
        val previouslyAuthorized = id in authorizedTabIds
        val entry = retained[id] ?: RetainedTab(id, siteUrl, issuer, name)
        try {
            val siteOrigin = requireNotNull(origin(entry.url))
            val issuerOrigin = requireNotNull(origin(entry.issuer))
            val view = WebView(activity)
            val popups = mutableSetOf<WebView>()
            val tab = Tab(id, entry.name, entry.url, view, popups)
            created = tab
            view.isSaveEnabled = false
            view.isSaveFromParentEnabled = false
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
                    Toast.makeText(activity, "Blocked navigation outside this site.", Toast.LENGTH_LONG).show()
                }

                override fun onPageFinished(view: WebView, url: String) {
                    if (EmbeddedFrame.loadFinished(view, url)) {
                        EmbeddedFrame.updateTitle(view, url, view.title)
                    }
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

                // @spec CLIENT-051 CLIENT-133
                override fun onCreateWindow(view: WebView, dialog: Boolean, gesture: Boolean, result: Message): Boolean {
                    val popup = WebView(activity)
                    popup.isSaveEnabled = false
                    popup.isSaveFromParentEnabled = false
                    popup.settings.allowFileAccess = false
                    popup.settings.allowContentAccess = false
                    popups.add(popup)
                    val mainHandler = Handler(Looper.getMainLooper())
                    var handled = false
                    fun releasePopup() {
                        if (popup !in popups) return
                        destroyView(popup)
                        popups.remove(popup)
                    }
                    fun handoff(url: String) {
                        if (handled || popup !in popups) return
                        handled = true
                        try {
                            openExternal(url)
                        } finally {
                            releasePopup()
                        }
                    }
                    popup.webViewClient = object : WebViewClient() {
                        override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                            if (!request.isForMainFrame || request.url.toString() == "about:blank") return false
                            handoff(request.url.toString())
                            return true
                        }

                        @Deprecated("Used by older Android WebViews")
                        override fun shouldOverrideUrlLoading(view: WebView, url: String): Boolean {
                            if (url == "about:blank") return false
                            handoff(url)
                            return true
                        }

                        // POST skips shouldOverrideUrlLoading. Supply an empty response
                        // on the resource thread; opening and destruction belong on the UI thread.
                        override fun shouldInterceptRequest(view: WebView, request: WebResourceRequest): WebResourceResponse? {
                            val url = request.url.toString()
                            if (url == "about:blank") return null
                            if (request.isForMainFrame) mainHandler.post { handoff(url) }
                            return WebResourceResponse("text/plain", "utf-8", 403, "Forbidden", emptyMap(), ByteArrayInputStream(ByteArray(0)))
                        }

                        // Defense in depth only: this callback is not pre-request interception.
                        override fun onPageStarted(view: WebView, url: String, favicon: Bitmap?) {
                            if (url == "about:blank") return
                            handoff(url)
                        }
                    }
                    popup.webChromeClient = object : WebChromeClient() {
                        override fun onCloseWindow(window: WebView) {
                            handled = true
                            releasePopup()
                        }
                    }
                    (result.obj as WebView.WebViewTransport).webView = popup
                    result.sendToTarget()
                    return true
                }
            }
            content.addView(view, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
            tab.frame = EmbeddedFrame.attach(
                activity, view, entry.name, entry.url, entry.issuer,
                returnToDigitalFortress = { showCatalog() },
                closeTab = { userMutation { closeTab(id) } },
                overview = overview,
                showTabs = { showCatalogTabOverview() },
            )
            tab.frame.setTabWarning(tabWarning)
            view.loadUrl(entry.url)
            openTabs[id] = tab
            retained.putIfAbsent(id, entry)
            authorizedTabIds.add(id)
            select(id)
        } catch (error: Exception) {
            created?.let { tab ->
                openTabs.remove(id)
                try {
                    tab.popups.toList().forEach { destroyView(it) }
                    tab.popups.clear()
                    destroyView(tab.view)
                    tab.removeControls()
                } catch (cleanup: Exception) {
                    error.addSuppressed(cleanup)
                }
            }
            selectedId = previousSelection
            if (!previouslyRetained) retained.remove(id)
            if (!previouslyAuthorized) authorizedTabIds.remove(id)
            retainedSelectedId = previousRetainedSelection
            previousSelection?.takeIf { openTabs.containsKey(it) }?.let { select(it) }
            throw error
        }
    }

    private fun select(id: String) {
        require(id in authorizedTabIds) { "This website is not available." }
        if (!openTabs.containsKey(id)) {
            val entry = retained[id] ?: error("This website tab is no longer open.")
            addTab(entry.id, entry.url, entry.issuer, entry.name)
            return
        }
        val focus = focusedTabControl()
        val previousIds = retained.keys.toList()
        selectedId = id
        retainedSelectedId = id
        catalogViews.forEach { (view, _) -> view.visibility = View.GONE }
        content.visibility = View.VISIBLE
        viewerVisible = activity.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)
        openTabs.values.forEach { tab ->
            tab.frame.setOverview(false)
            val selected = tab.id == id
            tab.frame.visibility = if (selected) View.VISIBLE else View.GONE
            tab.frame.back.isEnabled = selected
            if (selected && viewerVisible) tab.view.onResume()
            else tab.view.onPause()
        }
        openTabs.getValue(id).frame.hostOverview()
        refreshTabs()
        restoreTabControlFocus(focus, previousIds)
    }

    private fun focusedTabControl(): TabOverview.Focus? = overview.focusedControl()

    private fun restoreTabControlFocus(focus: TabOverview.Focus?, previousIds: List<String>) {
        if (openTabs.containsKey(selectedId)) overview.restoreFocus(focus, previousIds)
    }

    // @spec CLIENT-126 CLIENT-139
    private fun refreshTabs() {
        val info = retained.values
            .filter { it.id in authorizedTabIds }
            .map { TabInfo(it.id, it.name) }
        overview.update(info, selectedId, { userMutation { select(it) } }, { userMutation { closeTab(it) } })
        openTabs.values.forEach { it.frame.setTabCount(info.size) }
    }

    // @spec CLIENT-145
    private fun showCatalogTabOverview() {
        returnToCatalog()
        val channel = mutationChannel?.get() ?: return
        try {
            channel.sendObject(tabs().copy(overviewRequested = true))
        } catch (error: Exception) {
            android.util.Log.e("DigitalFortressEmbedded", "Could not request the catalog tab overview", error)
        }
    }

    // @spec CLIENT-127 CLIENT-135
    private fun returnToCatalog() {
        viewerVisible = false
        content.visibility = View.GONE
        openTabs.values.forEach { it.frame.back.isEnabled = false; it.view.onPause() }
        catalogViews.forEach { (view, visibility) -> view.visibility = visibility }
    }

    private fun openExternal(url: String) {
        if (origin(url) == null) return
        val uri = android.net.Uri.parse(url)
        try {
            activity.startActivity(Intent(Intent.ACTION_VIEW, uri).addCategory(Intent.CATEGORY_BROWSABLE))
        } catch (error: Exception) {
            android.util.Log.e("DigitalFortressEmbedded", "Could not open external link", error)
            Toast.makeText(activity, "Could not open the link in the system browser.", Toast.LENGTH_LONG).show()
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
        tab.removeControls()
    }

    // @spec CLIENT-128
    private fun removeTab(id: String) {
        val ids = retained.keys.toList()
        require(retained.containsKey(id)) { "This website tab is no longer open." }
        val focus = focusedTabControl()
        val wasVisible = content.visibility == View.VISIBLE
        val overviewOpen = openTabs[selectedId]?.frame?.isOverviewOpen == true
        val tab = openTabs[id]
        val neighbor = ids.getOrNull(ids.indexOf(id) + 1) ?: ids.getOrNull(ids.indexOf(id) - 1)
        if (tab != null) release(tab)
        openTabs.remove(id)
        retained.remove(id)
        authorizedTabIds.remove(id)
        if (retained.isEmpty()) {
            selectedId = null
            retainedSelectedId = null
            authorizedTabIds.clear()
            viewerVisible = false
            if (active?.get() === this) active = null
            detach()
        } else if (retainedSelectedId == id) {
            retainedSelectedId = neighbor
            try {
                select(requireNotNull(neighbor))
                if (!wasVisible) returnToCatalog()
                else if (overviewOpen) openTabs[selectedId]?.frame?.setOverview(true)
            } catch (error: Exception) {
                selectedId = null
                viewerVisible = false
                if (active?.get() === this) active = null
                try {
                    returnToCatalog()
                } catch (catalogError: Exception) {
                    error.addSuppressed(catalogError)
                }
                onDestroy(activity)
                throw error
            }
        } else {
            refreshTabs()
        }
        restoreTabControlFocus(focus, ids)
    }

    // @spec CLIENT-129 CLIENT-132
    private fun removeAllTabs() {
        returnToCatalog()
        var failure: Exception? = null
        retained.keys.toList().forEach { id ->
            try {
                openTabs[id]?.let { release(it) }
                openTabs.remove(id)
                retained.remove(id)
            } catch (error: Exception) {
                if (failure == null) failure = error else failure!!.addSuppressed(error)
            }
        }
        if (retained.isEmpty()) {
            selectedId = null
            retainedSelectedId = null
            authorizedTabIds.clear()
            viewerVisible = false
            if (active?.get() === this) active = null
            detach()
        } else {
            select(selectedId?.takeIf { openTabs.containsKey(it) } ?: openTabs.keys.first())
        }
        failure?.let { throw it }
    }

    // @spec CLIENT-127 CLIENT-131
    override fun onPause(owner: LifecycleOwner) {
        viewerVisible = false
        openTabs.values.forEach { it.view.onPause() }
        // @spec CLIENT-105
        CookieManager.getInstance().flush()
    }

    // @spec CLIENT-127 CLIENT-131
    override fun onResume(owner: LifecycleOwner) {
        viewerVisible = content.visibility == View.VISIBLE
        if (viewerVisible) openTabs[selectedId]?.view?.onResume()
    }

    // @spec CLIENT-126 CLIENT-130 CLIENT-131 CLIENT-133
    override fun onDestroy(owner: LifecycleOwner) {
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
        detach()
        if (active?.get() === this) active = null
    }

    private fun detach() {
        returnToCatalog()
        parent.removeView(content)
        activity.lifecycle.removeObserver(this)
        if (active?.get() === this) active = null
    }

    companion object {
        private var active: WeakReference<EmbeddedSiteViewer>? = null
        private var closeAllRevision = 0L
        private data class RetainedTab(val id: String, val url: String, val issuer: String, val name: String)
        private val retained = linkedMapOf<String, RetainedTab>()
        private var retainedSelectedId: String? = null
        private val authorizedTabIds = mutableSetOf<String>()
        private var mutationChannel: WeakReference<Channel>? = null
        private var tabWarning: String? = null

        fun setMutationChannel(channel: Channel?) {
            mutationChannel = channel?.let { WeakReference(it) }
        }

        fun clearMutationChannel(channel: Channel) {
            if (mutationChannel?.get() === channel) mutationChannel = null
        }

        // @spec CLIENT-130 CLIENT-133
        fun setTabWarning(warning: String?) {
            tabWarning = warning
            active?.get()?.openTabs?.values?.forEach { it.frame.setTabWarning(warning) }
        }

        fun setAuthorizedTabIds(ids: Set<String>) {
            if (authorizedTabIds == ids) return
            authorizedTabIds.clear()
            authorizedTabIds.addAll(ids)
            val viewer = active?.get() ?: return
            val selectedId = viewer.selectedId
            if (selectedId == null || selectedId !in authorizedTabIds) viewer.returnToCatalog()
            viewer.refreshTabs()
        }

        private fun userMutation(action: () -> Unit) {
            val before = tabs()
            var failure: Exception? = null
            try {
                action()
            } catch (error: Exception) {
                failure = error
            }
            val after = tabs()
            if (before.tabs != after.tabs || before.selectedId != after.selectedId ||
                before.closeAllRevision != after.closeAllRevision) {
                try {
                    mutationChannel?.get()?.sendObject(after)
                } catch (error: Exception) {
                    if (failure == null) failure = error else failure!!.addSuppressed(error)
                }
            }
            failure?.let { throw it }
        }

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
            val host = portal as? AppCompatActivity
            if (host == null || host.isFinishing || host.isDestroyed) {
                failed("The Digital Fortress catalog is unavailable.")
                return
            }
            try {
                var viewer = active?.get()
                if (viewer == null || viewer.activity !== host) {
                    viewer?.onDestroy(viewer.activity)
                    viewer = EmbeddedSiteViewer(host)
                    active = WeakReference(viewer)
                }
                viewer.addTab(siteId, url, issuerOrigin, siteName)
                opened()
            } catch (error: Exception) {
                android.util.Log.e("DigitalFortressEmbedded", "Could not open embedded website", error)
                failed("Could not open the embedded site. Please try again.")
            }
        }

        // @spec CLIENT-053 CLIENT-129 CLIENT-130 CLIENT-132
        fun close() {
            // Cancel restoration even when releasing a live WebView fails.
            closeAllRevision = Math.incrementExact(closeAllRevision)
            tabWarning = null
            val activity = active?.get()
            if (activity != null) activity.removeAllTabs()
            else {
                retained.clear()
                retainedSelectedId = null
                authorizedTabIds.clear()
            }
        }

        // @spec CLIENT-126 CLIENT-127 CLIENT-130 CLIENT-131 CLIENT-133
        fun tabs(): TabSnapshot {
            return TabSnapshot(retained.values.map { TabInfo(it.id, it.name) }, retainedSelectedId,
                closeAllRevision, active?.get()?.viewerVisible ?: false)
        }

        // @spec CLIENT-125 CLIENT-126 CLIENT-128 CLIENT-131
        fun reorderTabs(ids: List<String>) {
            val orderedEntries = linkedMapOf<String, RetainedTab>()
            ids.forEach { id -> retained[id]?.let { orderedEntries[id] = it } }
            retained.forEach { (id, entry) -> orderedEntries.putIfAbsent(id, entry) }
            retained.clear()
            retained.putAll(orderedEntries)
            val activity = active?.get() ?: return
            val ordered = linkedMapOf<String, Tab>()
            ids.forEach { id -> activity.openTabs[id]?.let { ordered[id] = it } }
            activity.openTabs.forEach { (id, tab) -> ordered.putIfAbsent(id, tab) }
            activity.openTabs.clear()
            activity.openTabs.putAll(ordered)
            activity.refreshTabs()
        }

        // @spec CLIENT-126 CLIENT-133
        fun selectTab(
            portal: Activity, siteId: String,
            selected: () -> Unit = {}, failed: (String) -> Unit = { error(it) },
        ) {
            val entry = retained[siteId]
            if (entry == null) {
                failed("This website tab is no longer open.")
                return
            }
            openTab(portal, siteId, entry.url, entry.issuer, entry.name, selected, failed)
        }

        // @spec CLIENT-128 CLIENT-133
        fun closeTab(siteId: String) {
            val activity = active?.get()
            if (activity != null && retained.containsKey(siteId)) activity.removeTab(siteId)
            else if (retained.containsKey(siteId)) {
                val ids = retained.keys.toList()
                val index = ids.indexOf(siteId)
                retained.remove(siteId)
                authorizedTabIds.remove(siteId)
                if (retainedSelectedId == siteId) {
                    retainedSelectedId = ids.getOrNull(index + 1) ?: ids.getOrNull(index - 1)
                }
            } else error("This website tab is no longer open.")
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
            tab.frame.home(siteUrl)
        }
    }
}
