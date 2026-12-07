package app.swick.digitalfortress.client

import android.app.Activity
import android.app.ActivityManager
import android.content.ComponentName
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
import app.tauri.plugin.Channel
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
    private var catalog: CatalogTarget? = null

    // @spec CLIENT-125 CLIENT-126 CLIENT-130 CLIENT-131 CLIENT-133
    override fun onCreate(savedInstanceState: Bundle?) {
        setTheme(androidx.appcompat.R.style.Theme_AppCompat_DayNight_NoActionBar)
        super.onCreate(savedInstanceState)
        val acceptsPending = pending.isNotEmpty() && pendingLaunchId == intent.getStringExtra("requestId")
        if (!acceptsPending && retained.isEmpty()) {
            finish()
            return
        }
        content = FrameLayout(this)
        setContentView(content)
        catalog = if (acceptsPending) pending.first().catalog else retainedCatalog
        active = WeakReference(this)
        // Rebuild only host-approved entry URLs held in this process. Framework
        // bundles are never a source of URLs, identities, or WebView history.
        val previousSelection = retainedSelectedId
        var recoveryFailed = false
        retained.values.toList().forEach { entry ->
            try {
                addTab(entry.id, entry.url, entry.issuer, entry.name)
            } catch (error: Exception) {
                recoveryFailed = true
                android.util.Log.e("DigitalFortressEmbedded", "Could not recover embedded tab", error)
            }
        }
        retainedSelectedId = previousSelection
        if (previousSelection != null && openTabs.containsKey(previousSelection)) select(previousSelection)
        else if (previousSelection != null) selectedId = null
        if (recoveryFailed) {
            setTabWarning("Some website tabs could not be recovered. Select them from the catalog to try again.")
        }
        if (acceptsPending) drainPending()
        if (openTabs.isEmpty() || selectedId == null) {
            viewerVisible = false
            active = null
            if (recoveryFailed) Toast.makeText(this, tabWarning, Toast.LENGTH_LONG).show()
            finish()
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (pending.isNotEmpty() && pendingLaunchId == intent.getStringExtra("requestId")) drainPending()
    }

    private fun drainPending() {
        catalog = pending.firstOrNull()?.catalog ?: catalog
        retainedCatalog = catalog
        pendingLaunchId = null
        while (pending.isNotEmpty() && !isFinishing) {
            val next = pending.removeAt(0)
            completeOpen(next)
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
        val previousRetainedSelection = retainedSelectedId
        val previouslyRetained = retained.containsKey(id)
        val entry = retained[id] ?: RetainedTab(id, siteUrl, issuer, name)
        try {
            val siteOrigin = requireNotNull(origin(entry.url))
            val issuerOrigin = requireNotNull(origin(entry.issuer))
            val view = WebView(this)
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
                    Toast.makeText(this@EmbeddedSiteActivity, "Blocked navigation outside this site.", Toast.LENGTH_LONG).show()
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

                override fun onCreateWindow(view: WebView, dialog: Boolean, gesture: Boolean, result: Message): Boolean {
                    val popup = WebView(this@EmbeddedSiteActivity)
                    popup.isSaveEnabled = false
                    popup.isSaveFromParentEnabled = false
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
                this, view, entry.name, entry.url, entry.issuer,
                returnToDigitalFortress = { showCatalog() },
                closeTab = { userMutation { closeTab(id) } },
                closeAllTabs = { userMutation { close() } },
            )
            tab.frame = view.parent.parent.parent as View
            EmbeddedFrame.setTabWarning(view, tabWarning)
            view.loadUrl(entry.url)
            openTabs[id] = tab
            retained.putIfAbsent(id, entry)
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
            if (!previouslyRetained) retained.remove(id)
            retainedSelectedId = previousRetainedSelection
            previousSelection?.takeIf { openTabs.containsKey(it) }?.let { select(it) }
            throw error
        }
    }

    private fun select(id: String) {
        if (!openTabs.containsKey(id)) {
            val entry = retained[id] ?: error("This website tab is no longer open.")
            addTab(entry.id, entry.url, entry.issuer, entry.name)
            return
        }
        val focus = focusedTabControl()
        val previousIds = retained.keys.toList()
        selectedId = id
        retainedSelectedId = id
        openTabs.values.forEach { tab ->
            val selected = tab.id == id
            tab.frame.visibility = if (selected) View.VISIBLE else View.GONE
            tab.back.isEnabled = selected
            if (selected && lifecycle.currentState.isAtLeast(androidx.lifecycle.Lifecycle.State.RESUMED)) tab.view.onResume()
            else tab.view.onPause()
        }
        refreshTabs()
        restoreTabControlFocus(focus, previousIds)
    }

    private fun focusedTabControl(): String? =
        openTabs.values.firstNotNullOfOrNull { EmbeddedFrame.focusedTabControl(it.view) }

    private fun restoreTabControlFocus(tag: String?, previousIds: List<String>) {
        openTabs[selectedId]?.let { EmbeddedFrame.restoreTabControlFocus(it.view, tag, previousIds) }
    }

    private fun refreshTabs() {
        val info = retained.values.map { TabInfo(it.id, it.name) }
        openTabs.values.forEach { tab ->
            EmbeddedFrame.updateTabs(tab.view, info, selectedId,
                { userMutation { select(it) } }, { userMutation { closeTab(it) } })
        }
    }

    private fun bringToFront(from: Activity) {
        from.startActivity(Intent(from, EmbeddedSiteActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_REORDER_TO_FRONT or Intent.FLAG_ACTIVITY_SINGLE_TOP))
    }

    // @spec CLIENT-127
    @Suppress("DEPRECATION")
    private fun returnToCatalog() {
        val target = catalog ?: error("The original Digital Fortress catalog is unavailable.")
        val intent = Intent().setComponent(target.component)
            .addFlags(Intent.FLAG_ACTIVITY_REORDER_TO_FRONT or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        val task = getSystemService(ActivityManager::class.java)?.appTasks?.firstOrNull {
            try {
                // persistentId works on API 21+ even when the task has no live Activity.
                it.taskInfo.persistentId == target.taskId
            } catch (error: IllegalArgumentException) {
                android.util.Log.w("DigitalFortressEmbedded", "A catalog task was removed during lookup", error)
                false
            }
        }
        if (task != null) {
            try {
                task.startActivity(this, intent, null)
                return
            } catch (error: IllegalArgumentException) {
                android.util.Log.w("DigitalFortressEmbedded", "The original catalog task was removed during launch", error)
            }
        }
        startActivity(intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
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
        val ids = retained.keys.toList()
        require(retained.containsKey(id)) { "This website tab is no longer open." }
        val focus = focusedTabControl()
        val tab = openTabs[id]
        val neighbor = ids.getOrNull(ids.indexOf(id) + 1) ?: ids.getOrNull(ids.indexOf(id) - 1)
        if (retained.size == 1) returnToCatalog()
        if (tab != null) release(tab)
        openTabs.remove(id)
        retained.remove(id)
        if (retained.isEmpty()) {
            selectedId = null
            retainedSelectedId = null
            viewerVisible = false
            if (active?.get() === this) active = null
            finish()
        } else if (retainedSelectedId == id) {
            retainedSelectedId = neighbor
            try {
                select(requireNotNull(neighbor))
            } catch (error: Exception) {
                selectedId = null
                viewerVisible = false
                if (active?.get() === this) active = null
                try {
                    returnToCatalog()
                } catch (catalogError: Exception) {
                    error.addSuppressed(catalogError)
                }
                finish()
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
            viewerVisible = false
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

    // @spec CLIENT-126 CLIENT-130 CLIENT-131 CLIENT-133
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
        catalog = null
        if (active?.get() === this) active = null
        super.onDestroy()
    }

    companion object {
        private data class CatalogTarget(val component: ComponentName, val taskId: Int)
        private data class OpenRequest(
            val requestId: String, val siteId: String, val url: String, val issuer: String, val name: String,
            val catalog: CatalogTarget, val opened: () -> Unit, val failed: (String) -> Unit,
        )
        private val pending = mutableListOf<OpenRequest>()
        private var pendingLaunchId: String? = null
        private var active: WeakReference<EmbeddedSiteActivity>? = null
        private var closeAllRevision = 0L
        private data class RetainedTab(val id: String, val url: String, val issuer: String, val name: String)
        private val retained = linkedMapOf<String, RetainedTab>()
        private var retainedSelectedId: String? = null
        private var retainedCatalog: CatalogTarget? = null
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
            active?.get()?.openTabs?.values?.forEach { EmbeddedFrame.setTabWarning(it.view, warning) }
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
            val request = OpenRequest(UUID.randomUUID().toString(), siteId, url, issuerOrigin, siteName,
                CatalogTarget(portal.componentName, portal.taskId), opened, failed)
            retainedCatalog = request.catalog
            active?.get()?.takeUnless { it.isFinishing || it.isDestroyed }?.let { activity ->
                activity.catalog = request.catalog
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
            tabWarning = null
            val activity = active?.get()
            if (activity != null) activity.removeAllTabs()
            else {
                retained.clear()
                retainedSelectedId = null
            }
            if (retained.isEmpty()) retainedCatalog = null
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
            val cancelled = pending.filter { it.siteId == siteId }
            pending.removeAll(cancelled.toSet())
            if (pending.isEmpty()) pendingLaunchId = null
            cancelled.forEach { it.failed("Opening the embedded site was cancelled.") }
            val activity = active?.get()
            if (activity != null && retained.containsKey(siteId)) activity.removeTab(siteId)
            else if (retained.containsKey(siteId)) {
                val ids = retained.keys.toList()
                val index = ids.indexOf(siteId)
                retained.remove(siteId)
                if (retainedSelectedId == siteId) {
                    retainedSelectedId = ids.getOrNull(index + 1) ?: ids.getOrNull(index - 1)
                }
                if (retained.isEmpty()) retainedCatalog = null
            } else require(cancelled.isNotEmpty()) { "This website tab is no longer open." }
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
