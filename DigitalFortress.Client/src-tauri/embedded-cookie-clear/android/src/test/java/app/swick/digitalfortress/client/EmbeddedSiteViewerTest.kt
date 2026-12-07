package app.swick.digitalfortress.client

import android.os.Handler
import android.os.Looper
import android.os.Message
import android.view.View
import android.view.ViewGroup
import android.webkit.CookieManager
import android.webkit.WebView
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import app.tauri.plugin.Channel
import com.fasterxml.jackson.databind.ObjectMapper
import org.json.JSONObject
import org.junit.After
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.Implementation
import org.robolectric.annotation.Implements
import org.robolectric.shadows.ShadowWebView

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], manifest = Config.NONE)
class EmbeddedSiteViewerTest {
    @Implements(WebView::class)
    class RetryableWebViewShadow : ShadowWebView() {
        companion object {
            var failDestroy = false
            var failedEntry: String? = null
            var destroyCount = 0
        }
        @Implementation
        override fun destroy() {
            check(!failDestroy) { "WebView destruction failed." }
            super.destroy()
            destroyCount++
        }
        @Implementation
        override fun loadUrl(url: String) {
            check(url != failedEntry) { "The website entry could not be recovered." }
            super.loadUrl(url)
        }
    }

    @After
    fun cleanup() {
        RetryableWebViewShadow.failDestroy = false
        RetryableWebViewShadow.failedEntry = null
        EmbeddedSiteViewer.close()
        EmbeddedSiteViewer.setMutationChannel(null)
    }

    private fun catalog() = Robolectric.buildActivity(AppCompatActivity::class.java).also {
        it.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
        it.setup()
        it.get().setContentView(TextView(it.get()).apply { tag = "catalog"; text = "Original catalog" })
    }

    private fun open(activity: AppCompatActivity, id: String = "managed:a", url: String = "https://media.example.com/first") {
        EmbeddedSiteViewer.openTab(activity, id, url, "https://identity.example.com", id, {}, { fail(it) })
    }

    private fun views(activity: AppCompatActivity): List<WebView> =
        generateSequence(listOf<View>(activity.window.decorView)) { level ->
            level.flatMap { view -> (view as? ViewGroup)?.let { group ->
                (0 until group.childCount).map(group::getChildAt)
            } ?: emptyList() }.ifEmpty { null }
        }.flatten().filterIsInstance<WebView>().toList()

    private fun selected(activity: AppCompatActivity): WebView =
        views(activity).single { EmbeddedFrame.frameOf(it)?.visibility == View.VISIBLE }

    private fun frameView(view: WebView): View = requireNotNull(EmbeddedFrame.frameOf(view))

    private fun control(view: WebView, tag: String): View = frameView(view).findViewWithTag(tag)

    // @spec CLIENT-125 CLIENT-127 CLIENT-135
    @Test
    fun opensAndResumesInTheOriginalActivityWithoutStartingAnotherWindow() {
        val activity = catalog().get()
        val original = activity.findViewById<ViewGroup>(android.R.id.content).getChildAt(0)
        open(activity)
        val view = selected(activity)
        assertNull(shadowOf(activity).nextStartedActivity)
        assertEquals(View.GONE, original.visibility)
        EmbeddedSiteViewer.showCatalog()
        assertEquals(View.VISIBLE, original.visibility)
        assertFalse(EmbeddedSiteViewer.tabs().viewerVisible)
        EmbeddedSiteViewer.selectTab(activity, "managed:a")
        assertSame(view, selected(activity))
        assertNull(shadowOf(activity).nextStartedActivity)
        assertFalse(activity.isFinishing)
    }

    // @spec CLIENT-126 CLIENT-128 CLIENT-134
    @Test
    fun overviewButtonBackSelectionAndClosureRetainPagesAndKeepTheOverviewOpen() {
        val activity = catalog().get()
        open(activity)
        val first = selected(activity)
        shadowOf(first).pushEntryToHistory("https://media.example.com/retained")
        open(activity, "personal:b")
        val second = selected(activity)
        assertFalse(EmbeddedFrame.isOverviewOpen(second))
        control(second, "embedded-tab-count").performClick()
        assertTrue(EmbeddedFrame.isOverviewOpen(second))
        activity.onBackPressedDispatcher.onBackPressed()
        assertFalse(EmbeddedFrame.isOverviewOpen(second))
        assertTrue(control(second, "embedded-tab-count").hasFocus())
        assertSame(second, selected(activity))
        control(second, "embedded-tab-count").performClick()
        control(second, "embedded-tab:managed:a").performClick()
        assertSame(first, selected(activity))
        assertFalse(EmbeddedFrame.isOverviewOpen(first))
        assertEquals("https://media.example.com/retained", first.url)
        control(first, "embedded-tab-count").performClick()
        control(first, "embedded-tab-close:managed:a").requestFocus()
        control(first, "embedded-tab-close:managed:a").performClick()
        assertSame(second, selected(activity))
        assertTrue(EmbeddedFrame.isOverviewOpen(second))
        assertTrue(control(second, "embedded-tab-close:personal:b").hasFocus())
    }

    // @spec CLIENT-127 CLIENT-128 CLIENT-129
    @Test
    fun backAtEntryAndCloseAllRestoreTheCatalogWithoutClearingCookies() {
        val activity = catalog().get()
        open(activity)
        val first = selected(activity)
        CookieManager.getInstance().setCookie("https://media.example.com", "session=retained")
        activity.onBackPressedDispatcher.onBackPressed()
        assertEquals(View.VISIBLE, activity.window.decorView.findViewWithTag<View>("catalog").visibility)
        assertEquals(listOf("managed:a"), EmbeddedSiteViewer.tabs().tabs.map { it.id })
        open(activity)
        assertSame(first, selected(activity))
        open(activity, "managed:b")
        EmbeddedSiteViewer.close()
        assertEquals(0, views(activity).size)
        assertEquals(View.VISIBLE, activity.window.decorView.findViewWithTag<View>("catalog").visibility)
        assertFalse(activity.isFinishing)
        assertEquals("session=retained", CookieManager.getInstance().getCookie("https://media.example.com"))
    }

    // @spec CLIENT-125 CLIENT-128
    @Test
    fun identitiesRemainSourceQualifiedAndCloseSelectsNextThenPrevious() {
        val activity = catalog().get()
        open(activity)
        val first = selected(activity)
        open(activity)
        assertSame(first, selected(activity))
        open(activity, "personal:a")
        open(activity, "managed:c")
        EmbeddedSiteViewer.selectTab(activity, "personal:a")
        EmbeddedSiteViewer.closeTab("personal:a")
        assertEquals("managed:c", EmbeddedSiteViewer.tabs().selectedId)
        EmbeddedSiteViewer.closeTab("managed:c")
        assertEquals("managed:a", EmbeddedSiteViewer.tabs().selectedId)
        assertSame(first, selected(activity))
    }

    // @spec CLIENT-130 CLIENT-131 CLIENT-133 CLIENT-135
    @Test
    fun recreationKeepsOnlyTrustedIdentitiesAndRebuildsAtEntryWithoutNewActivities() {
        val controller = catalog()
        open(controller.get())
        val old = selected(controller.get())
        shadowOf(old).pushEntryToHistory("https://media.example.com/private-history")
        controller.pause().stop().destroy()
        assertEquals(listOf("managed:a"), EmbeddedSiteViewer.tabs().tabs.map { it.id })
        val recreated = catalog().get()
        EmbeddedSiteViewer.selectTab(recreated, "managed:a")
        val fresh = selected(recreated)
        assertNotSame(old, fresh)
        assertEquals("https://media.example.com/first", fresh.url)
        assertFalse(fresh.canGoBack())
        assertNull(shadowOf(recreated).nextStartedActivity)
    }

    // @spec CLIENT-127 CLIENT-128 CLIENT-131 CLIENT-135
    @Test
    fun lifecycleAndClosingTheSelectedTabFromCatalogNeverRevealAHiddenViewer() {
        val controller = catalog()
        val activity = controller.get()
        open(activity)
        open(activity, "managed:b")
        val revision = EmbeddedSiteViewer.tabs().closeAllRevision
        assertTrue(EmbeddedSiteViewer.tabs().viewerVisible)
        controller.pause()
        assertFalse(EmbeddedSiteViewer.tabs().viewerVisible)
        controller.resume()
        assertTrue(EmbeddedSiteViewer.tabs().viewerVisible)
        EmbeddedSiteViewer.showCatalog()
        controller.pause().resume()
        EmbeddedSiteViewer.closeTab("managed:b")
        assertFalse(EmbeddedSiteViewer.tabs().viewerVisible)
        assertEquals("managed:a", EmbeddedSiteViewer.tabs().selectedId)
        assertEquals(View.VISIBLE, activity.window.decorView.findViewWithTag<View>("catalog").visibility)
        assertEquals(revision, EmbeddedSiteViewer.tabs().closeAllRevision)
    }

    // @spec CLIENT-125 CLIENT-128 CLIENT-130
    @Test
    fun restoringOrderRetainsLivePagesAndUsesTheRestoredCloseNeighbor() {
        val activity = catalog().get()
        open(activity)
        val first = selected(activity)
        shadowOf(first).pushEntryToHistory("https://media.example.com/retained")
        open(activity, "managed:b")
        open(activity, "managed:c")
        EmbeddedSiteViewer.reorderTabs(listOf("managed:b", "managed:a", "managed:c"))
        EmbeddedSiteViewer.selectTab(activity, "managed:a")
        assertSame(first, selected(activity))
        assertEquals("https://media.example.com/retained", first.url)
        EmbeddedSiteViewer.closeTab("managed:a")
        assertEquals("managed:c", EmbeddedSiteViewer.tabs().selectedId)
    }

    // @spec CLIENT-126 CLIENT-127 CLIENT-130 CLIENT-133
    @Test
    fun nativeMutationsNotifyTheHostAndWarningsRemainVisibleAboveTheOverview() {
        val activity = catalog().get()
        val messages = mutableListOf<JSONObject>()
        val channel = Channel(1, { messages.add(JSONObject(it)) }, ObjectMapper())
        EmbeddedSiteViewer.setMutationChannel(channel)
        open(activity)
        open(activity, "managed:b")
        assertTrue(messages.isEmpty())
        val second = selected(activity)
        control(second, "embedded-tab-count").performClick()
        EmbeddedSiteViewer.setTabWarning("Could not save tabs. Retry from the catalog.")
        assertEquals("Could not save tabs. Retry from the catalog.",
            (control(second, "embedded-tab-warning") as TextView).text.toString())
        control(second, "embedded-tab-close:managed:a").performClick()
        assertEquals(1, messages.size)
        assertEquals("managed:b", messages.single().getString("selectedId"))
        assertFalse(messages.single().toString().contains("https://"))
    }

    // @spec CLIENT-126 CLIENT-133 CLIENT-139
    @Test
    fun nativeOverviewAndSelectionRespectTheHostAuthorizedTabList() {
        val activity = catalog().get()
        open(activity, "managed:a")
        open(activity, "managed:b")
        val selectedView = selected(activity)

        EmbeddedSiteViewer.setAuthorizedTabIds(setOf("managed:b"))
        control(selectedView, "embedded-tab-count").performClick()
        val frame = frameView(selectedView)
        assertNull(frame.findViewWithTag<View>("embedded-tab:managed:a"))
        assertNotNull(frame.findViewWithTag<View>("embedded-tab:managed:b"))

        var failure: String? = null
        EmbeddedSiteViewer.selectTab(activity, "managed:a", {}, { failure = it })
        assertNotNull(failure)
        assertSame(selectedView, selected(activity))

        EmbeddedSiteViewer.setAuthorizedTabIds(setOf("managed:a"))
        assertFalse(EmbeddedSiteViewer.tabs().viewerVisible)
        assertEquals(View.VISIBLE, activity.window.decorView.findViewWithTag<View>("catalog").visibility)
    }

    // @spec CLIENT-128 CLIENT-129 CLIENT-133
    @Test
    @Config(shadows = [RetryableWebViewShadow::class])
    fun failedClosuresStayVisibleAndRetryable() {
        val activity = catalog().get()
        open(activity)
        val original = selected(activity)
        RetryableWebViewShadow.failDestroy = true
        assertThrows(IllegalStateException::class.java) { EmbeddedSiteViewer.closeTab("managed:a") }
        assertSame(original, selected(activity))
        assertEquals(1, EmbeddedSiteViewer.tabs().tabs.size)
        assertThrows(IllegalStateException::class.java) { EmbeddedSiteViewer.close() }
        assertSame(original, selected(activity))
        assertTrue(EmbeddedSiteViewer.tabs().viewerVisible)
        RetryableWebViewShadow.failDestroy = false
        EmbeddedSiteViewer.close()
        assertTrue(EmbeddedSiteViewer.tabs().tabs.isEmpty())
    }

    // @spec CLIENT-128 CLIENT-130 CLIENT-133 CLIENT-135
    @Test
    @Config(shadows = [RetryableWebViewShadow::class])
    fun failedNeighborRecoveryReleasesRemainingLiveViewsAndKeepsTrustedIdentitiesRetryable() {
        val controller = catalog()
        open(controller.get())
        open(controller.get(), "managed:b", "https://b.example.com/entry")
        open(controller.get(), "managed:c")
        controller.pause().stop().destroy()
        val activity = catalog().get()
        EmbeddedSiteViewer.selectTab(activity, "managed:c")
        EmbeddedSiteViewer.selectTab(activity, "managed:a")
        RetryableWebViewShadow.failedEntry = "https://b.example.com/entry"
        val destroyedBefore = RetryableWebViewShadow.destroyCount
        assertThrows(IllegalStateException::class.java) { EmbeddedSiteViewer.closeTab("managed:a") }
        assertEquals(destroyedBefore + 3, RetryableWebViewShadow.destroyCount)
        assertEquals(listOf("managed:b", "managed:c"), EmbeddedSiteViewer.tabs().tabs.map { it.id })
        assertFalse(EmbeddedSiteViewer.tabs().viewerVisible)
        assertEquals(View.VISIBLE, activity.window.decorView.findViewWithTag<View>("catalog").visibility)
        RetryableWebViewShadow.failedEntry = null
        EmbeddedSiteViewer.selectTab(activity, "managed:b")
        assertEquals("https://b.example.com/entry", selected(activity).url)
    }

    // @spec CLIENT-051 CLIENT-133
    @Test
    fun exactOriginPolicyAndTitleUpdatesRemainAttachedToEachView() {
        val activity = catalog().get()
        open(activity)
        val view = selected(activity)
        @Suppress("DEPRECATION")
        fun blocked(url: String) = view.webViewClient.shouldOverrideUrlLoading(view, url)
        assertFalse(blocked("https://media.example.com/page"))
        assertFalse(blocked("https://identity.example.com/signin"))
        assertTrue(blocked("https://media.example.com.evil.test/page"))
        assertEquals("https://media.example.com.evil.test/page", shadowOf(activity).nextStartedActivity.dataString)
        view.webViewClient.onPageFinished(view, "https://media.example.com/page")
        view.webChromeClient!!.onReceivedTitle(view, "A retained title")
        assertEquals("A retained title", (control(view, "embedded-page-title") as TextView).text.toString())
    }

    private fun popup(view: WebView): WebView {
        val transport = view.WebViewTransport()
        val result = Message.obtain(Handler(Looper.getMainLooper())).apply { obj = transport }
        assertTrue(view.webChromeClient!!.onCreateWindow(view, false, true, result))
        return requireNotNull(transport.webView)
    }

    // @spec CLIENT-051 CLIENT-133
    @Test
    @Config(shadows = [RetryableWebViewShadow::class])
    fun popupDestinationsAreConsumedBeforeLoadingAndReleasedExactlyOnce() {
        val activity = catalog().get()
        open(activity)
        val view = selected(activity)
        for ((index, url) in listOf(
            "https://media.example.com/popup",
            "https://identity.example.com/login",
            "https://external.example.com/popup",
            "http://external.example.com/popup",
            "javascript:alert(1)", "file:///private", "https://", "not a URL",
        ).withIndex()) {
            val popup = popup(view)
            val destroyed = RetryableWebViewShadow.destroyCount
            @Suppress("DEPRECATION")
            val consumed = if (index % 2 == 0) {
                popup.webViewClient.shouldOverrideUrlLoading(popup, request(url))
            } else {
                popup.webViewClient.shouldOverrideUrlLoading(popup, url)
            }
            if (!consumed) popup.loadUrl(url)
            assertTrue(url, consumed)
            assertNull(url, shadowOf(popup).lastLoadedUrl)
            assertEquals(url, destroyed + 1, RetryableWebViewShadow.destroyCount)
            assertEquals(if (url.startsWith("http") && url != "https://") url else null,
                shadowOf(activity).nextStartedActivity?.dataString)
        }
        val destroyed = RetryableWebViewShadow.destroyCount
        EmbeddedSiteViewer.close()
        assertEquals(destroyed + 1, RetryableWebViewShadow.destroyCount)
    }

    private fun request(url: String, mainFrame: Boolean = true, method: String = "GET") =
        object : android.webkit.WebResourceRequest {
            override fun getUrl() = android.net.Uri.parse(url)
            override fun isForMainFrame() = mainFrame
            override fun isRedirect() = false
            override fun hasGesture() = true
            override fun getMethod() = method
            override fun getRequestHeaders() = emptyMap<String, String>()
        }

    // @spec CLIENT-051 CLIENT-133
    @Test
    @Config(shadows = [RetryableWebViewShadow::class])
    fun popupPostGetsAnEmptyResponseBeforeItsExternalHandoffAndCleanup() {
        val activity = catalog().get()
        open(activity)
        val popup = popup(selected(activity))
        val client = popup.webViewClient
        val destroyed = RetryableWebViewShadow.destroyCount
        val destination = "https://media.example.com/form"
        val response = java.util.concurrent.Executors.newSingleThreadExecutor().let { executor ->
            try {
                executor.submit<android.webkit.WebResourceResponse?> {
                    client.shouldInterceptRequest(popup, request(destination, method = "POST"))
                }.get()
            } finally {
                executor.shutdown()
            }
        }
        assertNotNull(response)
        assertEquals(403, response!!.statusCode)
        assertEquals(-1, response.data.read())
        shadowOf(Looper.getMainLooper()).idle()
        assertNull(shadowOf(popup).lastLoadedUrl)
        assertEquals(destination, shadowOf(activity).nextStartedActivity.dataString)
        assertEquals(destroyed + 1, RetryableWebViewShadow.destroyCount)
        client.onPageStarted(popup, destination, null)
        assertNull(shadowOf(activity).nextStartedActivity)
        assertEquals(destroyed + 1, RetryableWebViewShadow.destroyCount)
    }

    // @spec CLIENT-051 CLIENT-133
    @Test
    @Config(shadows = [RetryableWebViewShadow::class])
    fun blankPopupCanCloseWithoutOpeningADestinationOrLeakingItsView() {
        val activity = catalog().get()
        open(activity)
        val popup = popup(selected(activity))
        val destroyed = RetryableWebViewShadow.destroyCount
        popup.webViewClient.onPageStarted(popup, "about:blank", null)
        assertNull(shadowOf(activity).nextStartedActivity)
        assertEquals(destroyed, RetryableWebViewShadow.destroyCount)
        popup.webChromeClient!!.onCloseWindow(popup)
        assertEquals(destroyed + 1, RetryableWebViewShadow.destroyCount)
        EmbeddedSiteViewer.close()
        assertEquals(destroyed + 2, RetryableWebViewShadow.destroyCount)
    }

    // @spec CLIENT-051 CLIENT-133
    @Test
    fun postNavigationStillBlocksUnapprovedMainFramesBeforeFetchingContent() {
        val activity = catalog().get()
        open(activity)
        val view = selected(activity)
        fun request(url: String, mainFrame: Boolean) = object : android.webkit.WebResourceRequest {
            override fun getUrl() = android.net.Uri.parse(url)
            override fun isForMainFrame() = mainFrame
            override fun isRedirect() = false
            override fun hasGesture() = true
            override fun getMethod() = "POST"
            override fun getRequestHeaders() = emptyMap<String, String>()
        }
        val blocked = view.webViewClient.shouldInterceptRequest(view, request("https://evil.example.com/steal", true))
        assertNotNull(blocked)
        assertEquals(403, blocked!!.statusCode)
        assertEquals(-1, blocked.data.read())
        assertNull(shadowOf(activity).nextStartedActivity)
        for (url in listOf("https://media.example.com/form", "https://identity.example.com/login")) {
            assertNull(view.webViewClient.shouldInterceptRequest(view, request(url, true)))
        }
        assertNull(view.webViewClient.shouldInterceptRequest(view, request("https://cdn.example.com/app.js", false)))
    }

    // @spec CLIENT-132 CLIENT-133
    @Test
    fun invalidOpensDoNotReplaceCatalogAndExplicitClosePreventsRecreation() {
        val activity = catalog().get()
        var error: String? = null
        EmbeddedSiteViewer.openTab(activity, "a", "http://insecure.test", "https://identity.example.com",
            "A", { fail("Unexpected success") }, { error = it })
        assertNotNull(error)
        assertEquals(0, views(activity).size)
        assertEquals(View.VISIBLE, activity.window.decorView.findViewWithTag<View>("catalog").visibility)
        open(activity)
        EmbeddedSiteViewer.close()
        var missing: String? = null
        EmbeddedSiteViewer.selectTab(activity, "managed:a", {}, { missing = it })
        assertNotNull(missing)
        assertEquals(0, views(activity).size)
    }
}
