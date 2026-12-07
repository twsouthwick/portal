package app.swick.digitalfortress.client

import android.app.ActivityManager
import android.content.Context
import android.content.Intent
import android.os.Looper
import android.os.Bundle
import android.webkit.CookieManager
import android.webkit.WebView
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import org.junit.Assert.*
import org.junit.After
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.Implementation
import org.robolectric.annotation.Implements
import org.robolectric.shadows.ShadowWebView
import org.robolectric.shadows.ShadowAppTask
import app.tauri.plugin.Channel
import com.fasterxml.jackson.databind.ObjectMapper
import org.json.JSONObject

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], manifest = Config.NONE)
class EmbeddedSiteActivityTest {
    private var mutationChannel: Channel? = null

    private fun listen(messages: MutableList<JSONObject>) {
        val channel = Channel(1, { messages.add(JSONObject(it)) }, ObjectMapper())
        EmbeddedSiteActivity.setMutationChannel(channel)
        mutationChannel = channel
    }

    @Implements(WebView::class)
    class RetryableWebViewShadow : ShadowWebView() {
        companion object {
            var failDestroy = false
            var failedEntries = emptySet<String>()
        }

        @Implementation
        override fun destroy() {
            check(!failDestroy) { "WebView destruction failed." }
            super.destroy()
        }

        @Implementation
        override fun loadUrl(url: String) {
            check(url !in failedEntries) { "The website entry could not be recovered." }
            super.loadUrl(url)
        }
    }

    class CatalogTaskActivity : AppCompatActivity() {
        override fun getTaskId(): Int = 41
    }

    @Implements(ActivityManager.AppTask::class)
    class RecordingAppTaskShadow : ShadowAppTask() {
        companion object {
            val starts = mutableListOf<Pair<Int, Intent>>()
            var removedDuringStart = false
        }

        @Suppress("DEPRECATION")
        @Implementation
        override fun startActivity(context: Context, intent: Intent, options: Bundle?) {
            starts.add(getTaskInfo().persistentId to Intent(intent))
            require(!removedDuringStart) { "The original task was removed." }
        }
    }

    @After
    fun cleanup() {
        EmbeddedSiteActivity.close()
        if (mutationChannel != null) {
            EmbeddedSiteActivity.setMutationChannel(null)
            mutationChannel = null
        }
    }

    private fun views(activity: EmbeddedSiteActivity): List<WebView> =
        generateSequence(listOf<android.view.View>(activity.window.decorView)) { level ->
            level.flatMap { v -> (v as? android.view.ViewGroup)?.let { g ->
                (0 until g.childCount).map(g::getChildAt)
            } ?: emptyList() }.ifEmpty { null }
        }.flatten().filterIsInstance<WebView>().toList()

    private fun openTab(portal: AppCompatActivity, id: String, url: String = "https://media.example.com/first") {
        EmbeddedSiteActivity.openTab(portal, id, url, "https://identity.example.com", id, {}, { fail(it) })
    }

    // @spec CLIENT-123 CLIENT-126
    @Test
    fun refreshActsOnTheSelectedTabWithoutReloadingOtherTabs() {
        val portal = portal()
        openTab(portal, "A")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        val a = views(embedded).single()
        openTab(portal, "B", "https://other.example.com/entry")
        val b = views(embedded).last()
        (b.parent.parent.parent as android.view.View)
            .findViewWithTag<android.widget.ImageButton>("embedded-refresh").performClick()
        assertEquals(0, shadowOf(a).reloadInvocations)
        assertEquals(1, shadowOf(b).reloadInvocations)
        EmbeddedSiteActivity.selectTab(portal, "A")
        (a.parent.parent.parent as android.view.View)
            .findViewWithTag<android.widget.ImageButton>("embedded-refresh").performClick()
        assertEquals(1, shadowOf(a).reloadInvocations)
        assertEquals(1, shadowOf(b).reloadInvocations)
    }

    // @spec CLIENT-087 CLIENT-096
    @Test
    fun stalePageFinishedCannotReplaceTheCurrentTabTitle() {
        val portal = portal()
        openTab(portal, "A")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        val view = views(embedded).single()
        val client = view.webViewClient
        val old = "https://identity.example.com/login"
        val current = "https://media.example.com/next"
        client.onPageStarted(view, old, null)
        client.onPageStarted(view, current, null)
        EmbeddedFrame.updateTitle(view, current, "Current page")
        client.onPageFinished(view, old)
        val title = (view.parent.parent.parent as android.view.View)
            .findViewWithTag<TextView>("embedded-page-title")
        assertEquals("Current page", title.text)
    }

    // @spec CLIENT-127 CLIENT-132 CLIENT-133
    @Suppress("DEPRECATION")
    @Test
    @Config(shadows = [RecordingAppTaskShadow::class])
    fun catalogReturnsUseTheTrustedOriginalTaskAndFallBackIfThatTaskDisappears() {
        RecordingAppTaskShadow.starts.clear()
        val catalog = Robolectric.buildActivity(CatalogTaskActivity::class.java)
        catalog.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
        catalog.setup()
        val original = catalog.get()
        EmbeddedSiteActivity.openTab(original, "A", "https://media.example.com/first",
            "https://identity.example.com", "A", {}, { fail(it) })
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java,
            shadowOf(original).nextStartedActivity).setup().get()
        val manager = embedded.getSystemService(ActivityManager::class.java)
        fun task(id: Int): ActivityManager.AppTask = ShadowAppTask.newInstance().also {
            shadowOf(it).setTaskInfo(ActivityManager.RecentTaskInfo().apply {
                persistentId = id
                baseIntent = Intent().setComponent(original.componentName)
                    .setData(android.net.Uri.parse("https://evil.example.com/untrusted"))
                    .putExtra("siteUrl", "https://evil.example.com/untrusted")
            })
        }
        shadowOf(manager).setAppTasks(listOf(task(42), task(original.taskId)))
        catalog.pause().stop().destroy()
        try {
            EmbeddedSiteActivity.showCatalog()
            val (id, returned) = RecordingAppTaskShadow.starts.single()
            assertEquals(41, id)
            assertEquals(original.componentName, returned.component)
            assertEquals(0, returned.flags and Intent.FLAG_ACTIVITY_NEW_TASK)
            assertTrue(returned.flags and Intent.FLAG_ACTIVITY_REORDER_TO_FRONT != 0)
            assertTrue(returned.flags and Intent.FLAG_ACTIVITY_SINGLE_TOP != 0)
            assertNull(returned.data)
            assertNull(returned.extras)
            assertNull(shadowOf(embedded).nextStartedActivity)
            RecordingAppTaskShadow.removedDuringStart = true
            EmbeddedSiteActivity.showCatalog()
            val fallback = shadowOf(embedded).nextStartedActivity
            assertEquals(original.componentName, fallback.component)
            assertTrue(fallback.flags and Intent.FLAG_ACTIVITY_NEW_TASK != 0)
            assertNull(fallback.data)
            assertNull(fallback.extras)
            assertEquals(listOf("A"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
            assertFalse(embedded.isFinishing)
        } finally {
            RecordingAppTaskShadow.removedDuringStart = false
            shadowOf(manager).setAppTasks(emptyList())
            if (EmbeddedSiteActivity.tabs().tabs.isNotEmpty()) EmbeddedSiteActivity.selectTab(portal(), "A")
        }
    }

    // @spec CLIENT-127 CLIENT-132 CLIENT-133
    @Test
    fun catalogAndEmptyHistoryBackRecreateDestroyedCatalogWithoutLosingTabsOrCopyingLaunchData() {
        val catalog = Robolectric.buildActivity(AppCompatActivity::class.java)
        catalog.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
        catalog.setup()
        val original = catalog.get()
        original.intent.data = android.net.Uri.parse("https://evil.example.com/untrusted")
        original.intent.putExtra("siteUrl", "https://evil.example.com/untrusted")
        val component = original.componentName
        openTab(original, "A")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java,
            shadowOf(original).nextStartedActivity).setup().get()
        val view = views(embedded).single()
        CookieManager.getInstance().setCookie("https://media.example.com", "session=retained")
        catalog.pause().stop().destroy()
        assertTrue(original.isDestroyed)
        try {
            EmbeddedSiteActivity.showCatalog()
            val returned = shadowOf(embedded).nextStartedActivity
            assertEquals(component, returned.component)
            assertTrue(returned.flags and android.content.Intent.FLAG_ACTIVITY_NEW_TASK != 0)
            assertTrue(returned.flags and android.content.Intent.FLAG_ACTIVITY_REORDER_TO_FRONT != 0)
            assertEquals(0, returned.flags and android.content.Intent.FLAG_ACTIVITY_CLEAR_TASK)
            assertNull(returned.data)
            assertNull(returned.extras)
            val recreated = Robolectric.buildActivity(AppCompatActivity::class.java, returned)
            recreated.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
            recreated.setup()
            assertNotSame(original, recreated.get())
            assertSame(view, views(embedded).single())
            assertFalse(embedded.isFinishing)
            embedded.onBackPressedDispatcher.onBackPressed()
            val back = shadowOf(embedded).nextStartedActivity
            assertEquals(component, back.component)
            assertNull(back.data)
            assertNull(back.extras)
            assertFalse(embedded.isFinishing)
            assertSame(view, views(embedded).single())
            assertEquals(listOf("A"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
            assertEquals("session=retained", CookieManager.getInstance().getCookie("https://media.example.com"))
        } finally {
            if (EmbeddedSiteActivity.tabs().tabs.isNotEmpty()) EmbeddedSiteActivity.selectTab(portal(), "A")
        }
    }

    // @spec CLIENT-127 CLIENT-128 CLIENT-132 CLIENT-133
    @Test
    fun finalCloseRecreatesDestroyedCatalogBeforeReleasingTheLastView() {
        closeAfterCatalogDestruction(false)
    }

    // @spec CLIENT-127 CLIENT-129 CLIENT-132 CLIENT-133
    @Test
    fun closeAllRecreatesDestroyedCatalogBeforeReleasingEveryView() {
        closeAfterCatalogDestruction(true)
    }

    private fun closeAfterCatalogDestruction(closeAll: Boolean) {
        val catalog = Robolectric.buildActivity(AppCompatActivity::class.java)
        catalog.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
        catalog.setup()
        val original = catalog.get()
        val component = original.componentName
        openTab(original, "A")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java,
            shadowOf(original).nextStartedActivity).setup().get()
        if (closeAll) openTab(original, "B")
        val openedViews = views(embedded)
        val revision = EmbeddedSiteActivity.tabs().closeAllRevision
        CookieManager.getInstance().setCookie("https://media.example.com", "session=retained")
        catalog.pause().stop().destroy()
        val recreated = portal()
        assertTrue(original.isDestroyed)
        assertFalse(recreated.isDestroyed)
        try {
            if (closeAll) embedded.window.decorView.findViewWithTag<android.widget.Button>("embedded-close-all").performClick()
            else embedded.window.decorView.findViewWithTag<android.widget.ImageButton>("embedded-close").performClick()
            assertTrue(embedded.isFinishing)
            assertTrue(EmbeddedSiteActivity.tabs().tabs.isEmpty())
            assertFalse(EmbeddedSiteActivity.tabs().viewerVisible)
            assertEquals(revision + if (closeAll) 1 else 0, EmbeddedSiteActivity.tabs().closeAllRevision)
            openedViews.forEach { assertTrue(shadowOf(it).wasDestroyCalled()) }
            val returned = shadowOf(embedded).nextStartedActivity
            assertEquals(component, returned.component)
            assertTrue(returned.flags and android.content.Intent.FLAG_ACTIVITY_NEW_TASK != 0)
            assertNull(returned.data)
            assertNull(returned.extras)
            assertEquals("session=retained", CookieManager.getInstance().getCookie("https://media.example.com"))
        } finally {
            EmbeddedSiteActivity.tabs().selectedId?.let { EmbeddedSiteActivity.selectTab(recreated, it) }
        }
    }

    // @spec CLIENT-125 CLIENT-126 CLIENT-127 CLIENT-130 CLIENT-131 CLIENT-133
    @Test
    fun recreationRetainsApprovedIdentitiesAndSelectionWithoutTrustingBundleUrlsOrSavingHistory() {
        val portal = portal()
        openTab(portal, "managed:A")
        val intent = shadowOf(portal).nextStartedActivity
        val old = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent).setup()
        val a = views(old.get()).single()
        openTab(portal, "personal:B", "https://other.example.com/entry")
        EmbeddedSiteActivity.selectTab(portal, "managed:A")
        shadowOf(a).pushEntryToHistory("https://media.example.com/first")
        shadowOf(a).pushEntryToHistory("https://media.example.com/deep?token=must-not-save")
        val revision = EmbeddedSiteActivity.tabs().closeAllRevision
        val bundle = Bundle()
        old.saveInstanceState(bundle).pause().stop().destroy()
        assertEquals(listOf("managed:A", "personal:B"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        assertEquals("managed:A", EmbeddedSiteActivity.tabs().selectedId)
        assertFalse(EmbeddedSiteActivity.tabs().viewerVisible)
        assertEquals(revision, EmbeddedSiteActivity.tabs().closeAllRevision)
        assertFalse(bundle.toString().contains("must-not-save"))
        bundle.putString("siteUrl", "https://evil.example.com/untrusted")
        bundle.putString("issuerOrigin", "https://evil.example.com")
        bundle.putString("selectedId", "evil")
        val recreated = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent)
            .create(bundle).start().resume().visible().get()
        assertFalse(recreated.isFinishing)
        val restored = views(recreated)
        assertEquals(listOf("https://media.example.com/first", "https://other.example.com/entry"), restored.map { it.url })
        assertNotSame(a, restored.first())
        assertFalse(restored.first().canGoBack())
        assertEquals("managed:A", EmbeddedSiteActivity.tabs().selectedId)
        assertEquals(revision, EmbeddedSiteActivity.tabs().closeAllRevision)
    }

    // @spec CLIENT-128 CLIENT-129 CLIENT-132 CLIENT-133
    @Test
    fun explicitCloseDuringLifecycleLossPreventsLateBundleRecovery() {
        val portal = portal()
        openTab(portal, "managed:A")
        val intent = shadowOf(portal).nextStartedActivity
        val controller = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent).setup()
        val bundle = Bundle()
        controller.saveInstanceState(bundle).pause().stop().destroy()
        assertEquals(listOf("managed:A"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        EmbeddedSiteActivity.close()
        bundle.putString("siteUrl", "https://media.example.com/first")
        val late = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent)
            .create(bundle).start().resume().get()
        assertTrue(late.isFinishing)
        assertTrue(EmbeddedSiteActivity.tabs().tabs.isEmpty())
    }

    // @spec CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-130 CLIENT-133
    @Test
    @Config(shadows = [RetryableWebViewShadow::class])
    fun failedEntryRecoveryRetainsIdentityAndClosingItsNeighborReturnsCatalogInsteadOfAnEmptyViewer() {
        val portal = portal()
        openTab(portal, "A")
        val intent = shadowOf(portal).nextStartedActivity
        val controller = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent).setup()
        openTab(portal, "B", "https://b.example.com/entry")
        EmbeddedSiteActivity.selectTab(portal, "A")
        controller.pause().stop().destroy()
        RetryableWebViewShadow.failedEntries = setOf("https://b.example.com/entry")
        try {
            val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent).setup().get()
            assertEquals(listOf("A", "B"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
            assertEquals("A", EmbeddedSiteActivity.tabs().selectedId)
            assertEquals(1, views(embedded).size)
            assertEquals(android.view.View.VISIBLE,
                embedded.window.decorView.findViewWithTag<TextView>("embedded-tab-warning").visibility)
            val messages = mutableListOf<JSONObject>()
            listen(messages)
            val revision = EmbeddedSiteActivity.tabs().closeAllRevision
            embedded.window.decorView.findViewWithTag<android.widget.ImageButton>("embedded-tab-close:A").performClick()
            assertTrue(embedded.isFinishing)
            assertEquals(listOf("B"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
            assertEquals("B", EmbeddedSiteActivity.tabs().selectedId)
            assertFalse(EmbeddedSiteActivity.tabs().viewerVisible)
            assertEquals(revision, EmbeddedSiteActivity.tabs().closeAllRevision)
            assertEquals(1, messages.size)
            assertFalse(messages.single().getBoolean("viewerVisible"))
            EmbeddedSiteActivity.closeTab("B")
            assertTrue(EmbeddedSiteActivity.tabs().tabs.isEmpty())
        } finally {
            RetryableWebViewShadow.failedEntries = emptySet()
        }
    }

    // @spec CLIENT-126 CLIENT-128 CLIENT-129 CLIENT-130 CLIENT-133
    @Test
    fun nativeUserMutationsNotifyRustWithMetadataWhileCatalogIsHiddenAndHostControlsStayQuiet() {
        val portal = portal()
        portal.window.decorView.visibility = android.view.View.GONE
        val messages = mutableListOf<JSONObject>()
        listen(messages)
        openTab(portal, "A")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        val a = views(embedded).single()
        openTab(portal, "B", "https://other.example.com/entry")
        val b = views(embedded).last()
        EmbeddedSiteActivity.selectTab(portal, "B")
        EmbeddedSiteActivity.reorderTabs(listOf("A", "B"))
        assertTrue(messages.isEmpty())
        (b.parent.parent.parent as android.view.View).findViewWithTag<android.widget.Button>("embedded-tab:A").performClick()
        assertEquals("A", messages.single().getString("selectedId"))
        (a.parent.parent.parent as android.view.View).findViewWithTag<android.widget.ImageButton>("embedded-tab-close:B").performClick()
        assertEquals(2, messages.size)
        assertEquals("A", messages.last().getString("selectedId"))
        assertEquals(1, messages.last().getJSONArray("tabs").length())
        val revision = messages.last().getLong("closeAllRevision")
        (a.parent.parent.parent as android.view.View).findViewWithTag<android.widget.ImageButton>("embedded-close").performClick()
        assertEquals(3, messages.size)
        assertEquals(0, messages.last().getJSONArray("tabs").length())
        assertTrue(messages.last().isNull("selectedId"))
        assertEquals(revision, messages.last().getLong("closeAllRevision"))
        while (shadowOf(portal).nextStartedActivity != null) { }
        openTab(portal, "C")
        val next = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup()
        next.pause().resume()
        assertEquals(3, messages.size)
        next.get().window.decorView.findViewWithTag<android.widget.Button>("embedded-close-all").performClick()
        assertEquals(4, messages.size)
        assertEquals(revision + 1, messages.last().getLong("closeAllRevision"))
        assertFalse(messages.last().getBoolean("viewerVisible"))
        assertEquals(setOf("tabs", "selectedId", "closeAllRevision", "viewerVisible"), messages.last().keys().asSequence().toSet())
        EmbeddedSiteActivity.close()
        assertEquals(4, messages.size)
        val oldChannel = requireNotNull(mutationChannel)
        val replacementMessages = mutableListOf<JSONObject>()
        listen(replacementMessages)
        EmbeddedSiteActivity.clearMutationChannel(oldChannel)
        assertTrue(replacementMessages.isEmpty())
        openTab(portal, "D")
        val replacementViewer = Robolectric.buildActivity(EmbeddedSiteActivity::class.java,
            shadowOf(portal).nextStartedActivity).setup().get()
        replacementViewer.window.decorView.findViewWithTag<android.widget.ImageButton>("embedded-close").performClick()
        assertEquals(1, replacementMessages.size)
        assertEquals(4, messages.size)
        assertTrue(replacementMessages.single().isNull("selectedId"))
    }

    // @spec CLIENT-130 CLIENT-133
    @Test
    fun asynchronousSaveWarningsStayVisibleInNativeChromeAndCanBeClearedWithoutMutations() {
        val portal = portal()
        portal.window.decorView.visibility = android.view.View.GONE
        openTab(portal, "A")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        val messages = mutableListOf<JSONObject>()
        listen(messages)
        EmbeddedSiteActivity.setTabWarning("Restart restoration was not saved.")
        val banner = embedded.window.decorView.findViewWithTag<TextView>("embedded-tab-warning")
        assertNotNull(banner)
        assertEquals(android.view.View.VISIBLE, banner.visibility)
        assertEquals("Restart restoration was not saved.", banner.text)
        assertEquals(android.view.View.ACCESSIBILITY_LIVE_REGION_ASSERTIVE, banner.accessibilityLiveRegion)
        EmbeddedSiteActivity.setTabWarning(null)
        assertEquals(android.view.View.GONE, banner.visibility)
        assertTrue(messages.isEmpty())
        assertEquals("A", EmbeddedSiteActivity.tabs().selectedId)
    }

    // @spec CLIENT-126 CLIENT-128
    @Test
    fun tabControlFocusFollowsIdentityActionAndNextThenPreviousCloseNeighbor() {
        val portal = portal()
        openTab(portal, "A")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        openTab(portal, "B")
        openTab(portal, "C")
        fun frame(): android.view.View = views(embedded).single {
            (it.parent.parent.parent as android.view.View).visibility == android.view.View.VISIBLE
        }.parent.parent.parent as android.view.View
        val selectA = frame().findViewWithTag<android.widget.Button>("embedded-tab:A")
        assertTrue(selectA.requestFocus())
        selectA.performClick()
        assertEquals("embedded-tab:A", frame().findFocus()?.tag)
        EmbeddedSiteActivity.reorderTabs(listOf("A", "B", "C"))
        assertEquals("embedded-tab:A", frame().findFocus()?.tag)
        val closeB = frame().findViewWithTag<android.widget.ImageButton>("embedded-tab-close:B")
        assertTrue(closeB.requestFocus())
        closeB.performClick()
        assertEquals("embedded-tab-close:C", frame().findFocus()?.tag)
        openTab(portal, "B")
        EmbeddedSiteActivity.reorderTabs(listOf("A", "B", "C"))
        val closeActiveB = frame().findViewWithTag<android.widget.ImageButton>("embedded-tab-close:B")
        assertTrue(closeActiveB.requestFocus())
        closeActiveB.performClick()
        assertEquals("embedded-tab-close:C", frame().findFocus()?.tag)
        frame().findViewWithTag<android.widget.ImageButton>("embedded-tab-close:C").performClick()
        assertEquals("embedded-tab-close:A", frame().findFocus()?.tag)
        frame().findViewWithTag<android.widget.ImageButton>("embedded-tab-close:A").performClick()
        assertTrue(embedded.isFinishing)
        assertTrue(EmbeddedSiteActivity.tabs().tabs.isEmpty())
    }

    // @spec CLIENT-127 CLIENT-128 CLIENT-129 CLIENT-130 CLIENT-132
    @Test
    fun onlyExplicitCloseAllAdvancesRevisionIncludingWhenNoTabsAreLive() {
        val portal = portal()
        val before = EmbeddedSiteActivity.tabs().closeAllRevision
        openTab(portal, "first")
        val first = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        EmbeddedSiteActivity.showCatalog()
        first.onBackPressedDispatcher.onBackPressed()
        EmbeddedSiteActivity.closeTab("first")
        assertEquals(before, EmbeddedSiteActivity.tabs().closeAllRevision)
        assertTrue(first.isFinishing)

        openTab(portal, "second")
        val second = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        second.window.decorView.findViewWithTag<android.widget.Button>("embedded-close-all").performClick()
        assertEquals(before + 1, EmbeddedSiteActivity.tabs().closeAllRevision)
        assertTrue(EmbeddedSiteActivity.tabs().tabs.isEmpty())
        assertTrue(second.isFinishing)

        EmbeddedSiteActivity.close()
        assertEquals(before + 2, EmbeddedSiteActivity.tabs().closeAllRevision)
        var cancelled = false
        EmbeddedSiteActivity.openTab(portal, "pending", "https://media.example.com/first",
            "https://identity.example.com", "Pending", {}, { cancelled = true })
        EmbeddedSiteActivity.close()
        assertTrue(cancelled)
        assertEquals(before + 3, EmbeddedSiteActivity.tabs().closeAllRevision)
    }

    // @spec CLIENT-127 CLIENT-131
    @Test
    fun snapshotViewerVisibilityFollowsResumePauseAndFinalCloseWithoutChangingRevision() {
        val portal = portal()
        val revision = EmbeddedSiteActivity.tabs().closeAllRevision
        assertFalse(EmbeddedSiteActivity.tabs().viewerVisible)
        openTab(portal, "media")
        val controller = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup()
        assertTrue(EmbeddedSiteActivity.tabs().viewerVisible)
        controller.pause()
        assertFalse(EmbeddedSiteActivity.tabs().viewerVisible)
        assertEquals(listOf("media"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        controller.resume()
        assertTrue(EmbeddedSiteActivity.tabs().viewerVisible)
        assertEquals(revision, EmbeddedSiteActivity.tabs().closeAllRevision)
        EmbeddedSiteActivity.closeTab("media")
        assertFalse(EmbeddedSiteActivity.tabs().viewerVisible)
        assertEquals(revision, EmbeddedSiteActivity.tabs().closeAllRevision)
    }

    // @spec CLIENT-125 CLIENT-126 CLIENT-128 CLIENT-131
    @Test
    fun restoreOrderPreservesEarlyLiveViewsSelectionAndReordersCloseNeighbors() {
        val portal = portal()
        openTab(portal, "C", "https://c.example.com/entry")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        val c = views(embedded).single()
        shadowOf(c).pushEntryToHistory("https://c.example.com/entry")
        shadowOf(c).pushEntryToHistory("https://c.example.com/deep")
        val revision = EmbeddedSiteActivity.tabs().closeAllRevision
        EmbeddedSiteActivity.reorderTabs(listOf("A", "B", "C"))
        assertEquals(listOf("C"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        openTab(portal, "A", "https://a.example.com/entry")
        openTab(portal, "B", "https://b.example.com/entry")
        val retainedViews = views(embedded)
        EmbeddedSiteActivity.selectTab(portal, "C")
        while (shadowOf(portal).nextStartedActivity != null) { }
        EmbeddedSiteActivity.reorderTabs(listOf("A", "not-live"))
        assertEquals(listOf("A", "C", "B"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        EmbeddedSiteActivity.reorderTabs(listOf("A", "not-live", "B", "C", "A"))
        assertEquals(listOf("A", "B", "C"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        assertEquals("C", EmbeddedSiteActivity.tabs().selectedId)
        assertEquals(revision, EmbeddedSiteActivity.tabs().closeAllRevision)
        assertTrue(EmbeddedSiteActivity.tabs().viewerVisible)
        assertEquals(retainedViews, views(embedded))
        assertEquals("https://c.example.com/deep", c.url)
        assertTrue(c.canGoBack())
        val strip = (c.parent.parent.parent as android.view.View)
            .findViewWithTag<android.widget.HorizontalScrollView>("embedded-tabs")
        val row = strip.getChildAt(0) as android.widget.LinearLayout
        assertEquals(listOf("A", "B", "C"), (0 until row.childCount).map {
            ((row.getChildAt(it) as android.widget.LinearLayout).getChildAt(0) as android.widget.Button).text.toString()
        })
        assertNull(shadowOf(portal).nextStartedActivity)
        EmbeddedSiteActivity.closeTab("C")
        assertEquals("B", EmbeddedSiteActivity.tabs().selectedId)
        assertEquals(listOf("A", "B"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        assertEquals(retainedViews.drop(1), views(embedded))
    }

    // @spec CLIENT-125 CLIENT-126 CLIENT-133
    @Test
    fun duplicateIdentitySelectsRetainedViewAndDifferentSourcesRemainSeparate() {
        val portal = portal()
        openTab(portal, "managed:media")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        val original = views(embedded).single()
        shadowOf(original).pushEntryToHistory("https://media.example.com/first")
        shadowOf(original).pushEntryToHistory("https://media.example.com/second")
        EmbeddedFrame.loadFinished(original)
        EmbeddedFrame.updateTitle(original, "https://media.example.com/second", "Retained title")
        openTab(portal, "personal:media")
        assertEquals(2, views(embedded).size)
        val other = views(embedded).last()
        EmbeddedFrame.loadStarted(other)
        openTab(portal, "managed:media", "https://media.example.com/changed")
        assertSame(original, views(embedded).first())
        assertEquals("https://media.example.com/second", original.url)
        assertTrue(original.canGoBack())
        assertEquals("https://media.example.com/first", other.url)
        assertEquals("Retained title", (original.parent.parent.parent as android.view.View)
            .findViewWithTag<TextView>("embedded-page-title").text)
        assertEquals(android.view.View.VISIBLE, original.visibility)
        assertEquals(android.view.View.INVISIBLE, other.visibility)
        assertEquals("managed:media", EmbeddedSiteActivity.tabs().selectedId)
        assertEquals(listOf("managed:media", "personal:media"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        EmbeddedSiteActivity.home("https://media.example.com/first")
        assertEquals("https://media.example.com/first", other.url)
    }

    // @spec CLIENT-127 CLIENT-128 CLIENT-129
    @Test
    fun tabControlsRetainCatalogAndChooseNextThenPreviousWithoutClearingCookies() {
        val portal = portal()
        val details = TextView(portal).apply { text = "Original details" }
        portal.setContentView(details)
        CookieManager.getInstance().setCookie("https://media.example.com", "session=retained")
        openTab(portal, "a")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        openTab(portal, "b")
        openTab(portal, "c")
        EmbeddedSiteActivity.selectTab(portal, "b")
        EmbeddedSiteActivity.closeTab("b")
        assertEquals("c", EmbeddedSiteActivity.tabs().selectedId)
        assertEquals(2, views(embedded).size)
        EmbeddedSiteActivity.closeTab("c")
        assertEquals("a", EmbeddedSiteActivity.tabs().selectedId)
        EmbeddedSiteActivity.showCatalog()
        assertFalse(embedded.isFinishing)
        assertEquals(portal.javaClass.name, shadowOf(embedded).nextStartedActivity.component!!.className)
        assertSame(details, portal.findViewById<android.view.ViewGroup>(android.R.id.content).getChildAt(0))
        EmbeddedSiteActivity.closeTab("a")
        assertTrue(embedded.isFinishing)
        assertTrue(EmbeddedSiteActivity.tabs().tabs.isEmpty())
        assertEquals("session=retained", CookieManager.getInstance().getCookie("https://media.example.com"))
    }

    // @spec CLIENT-125 CLIENT-129 CLIENT-132
    @Test
    fun queuedOpensAreAllAcknowledgedAndCloseAllCancelsEveryPendingOpen() {
        val portal = portal()
        var opened = 0
        var cancelled = 0
        fun queue(id: String) = EmbeddedSiteActivity.openTab(
            portal, id, "https://media.example.com/first", "https://identity.example.com", id,
            { opened++ }, { cancelled++ },
        )
        queue("a")
        val intent = shadowOf(portal).nextStartedActivity
        queue("b")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent).setup().get()
        assertEquals(2, opened)
        assertEquals(listOf("a", "b"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        EmbeddedSiteActivity.close()
        assertTrue(embedded.isFinishing)
        queue("c")
        val lateIntent = shadowOf(portal).nextStartedActivity
        queue("d")
        EmbeddedSiteActivity.close()
        assertEquals(2, cancelled)
        val late = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, lateIntent).setup().get()
        assertTrue(late.isFinishing)
        assertTrue(EmbeddedSiteActivity.tabs().tabs.isEmpty())
    }

    // @spec CLIENT-127 CLIENT-132
    @Test
    fun cancellingTheFirstPendingTabStillOpensTheRemainingTabInTheRetainedViewerTask() {
        val portal = portal()
        var cancelled = false
        EmbeddedSiteActivity.openTab(portal, "a", "https://media.example.com/first",
            "https://identity.example.com", "A", {}, { cancelled = true })
        val intent = shadowOf(portal).nextStartedActivity
        assertTrue(intent.flags and android.content.Intent.FLAG_ACTIVITY_NEW_TASK != 0)
        openTab(portal, "b")
        EmbeddedSiteActivity.closeTab("a")
        assertTrue(cancelled)
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent).setup().get()
        assertFalse(embedded.isFinishing)
        assertEquals(listOf("b"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        EmbeddedSiteActivity.showCatalog()
        val catalogIntent = shadowOf(embedded).nextStartedActivity
        assertTrue(catalogIntent.flags and android.content.Intent.FLAG_ACTIVITY_NEW_TASK != 0)
    }

    // @spec CLIENT-125 CLIENT-126 CLIENT-128 CLIENT-133
    @Test
    fun closingAnInactiveTabKeepsSelectionHistoryAndPerTabOriginRestrictions() {
        val portal = portal()
        openTab(portal, "media")
        val controller = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup()
        val embedded = controller.get()
        val media = views(embedded).single()
        openTab(portal, "admin", "https://admin.example.com/start")
        val admin = views(embedded).last()
        shadowOf(admin).pushEntryToHistory("https://admin.example.com/start")
        shadowOf(admin).pushEntryToHistory("https://admin.example.com/deep")
        @Suppress("DEPRECATION")
        assertTrue(shadowOf(admin).webViewClient.shouldOverrideUrlLoading(admin, "https://media.example.com/first"))
        @Suppress("DEPRECATION")
        assertFalse(shadowOf(media).webViewClient.shouldOverrideUrlLoading(media, "https://media.example.com/first"))
        EmbeddedSiteActivity.closeTab("media")
        assertSame(admin, views(embedded).single())
        assertEquals("admin", EmbeddedSiteActivity.tabs().selectedId)
        assertEquals("https://admin.example.com/deep", admin.url)
        assertTrue(admin.canGoBack())
        controller.pause().stop().destroy()
        assertEquals(listOf("admin"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
        assertEquals("admin", EmbeddedSiteActivity.tabs().selectedId)
        assertFalse(EmbeddedSiteActivity.tabs().viewerVisible)
        assertFalse(portal.isFinishing)
    }

    // @spec CLIENT-128 CLIENT-129 CLIENT-132 CLIENT-133
    @Test
    @Config(shadows = [RetryableWebViewShadow::class])
    fun failedCloseAndCloseAllKeepTabsAttachedAndRetryable() {
        val portal = portal()
        openTab(portal, "a")
        val embedded = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, shadowOf(portal).nextStartedActivity).setup().get()
        openTab(portal, "b")
        val revision = EmbeddedSiteActivity.tabs().closeAllRevision
        RetryableWebViewShadow.failDestroy = true
        try {
            assertThrows(IllegalStateException::class.java) { EmbeddedSiteActivity.closeTab("a") }
            assertEquals(revision, EmbeddedSiteActivity.tabs().closeAllRevision)
            assertThrows(IllegalStateException::class.java) { EmbeddedSiteActivity.close() }
            assertEquals(revision + 1, EmbeddedSiteActivity.tabs().closeAllRevision)
            assertEquals(listOf("a", "b"), EmbeddedSiteActivity.tabs().tabs.map { it.id })
            assertEquals("b", EmbeddedSiteActivity.tabs().selectedId)
            assertEquals(2, views(embedded).size)
            assertFalse(embedded.isFinishing)
        } finally {
            RetryableWebViewShadow.failDestroy = false
        }
        EmbeddedSiteActivity.closeTab("a")
        EmbeddedSiteActivity.close()
        assertTrue(EmbeddedSiteActivity.tabs().tabs.isEmpty())
        assertTrue(embedded.isFinishing)
    }

    private fun portal(): AppCompatActivity {
        val controller = Robolectric.buildActivity(AppCompatActivity::class.java)
        controller.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
        return controller.setup().get()
    }

    private fun open(portal: AppCompatActivity): EmbeddedSiteActivity {
        EmbeddedSiteActivity.open(
            portal, "https://media.example.com/first", "https://identity.example.com", "Media",
            { }, { fail(it) },
        )
        val intent = shadowOf(portal).nextStartedActivity
        assertEquals(EmbeddedSiteActivity::class.java.name, intent.component!!.className)
        return Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent).setup().get()
    }

    // @spec CLIENT-064 CLIENT-065 CLIENT-105 CLIENT-127
    @Test
    fun returningRepeatedlyRetainsTheOriginalPortalContentAndPersistentCookies() {
        val portal = portal()
        val details = TextView(portal).apply { text = "Launching site details" }
        portal.setContentView(details)
        val cookies = CookieManager.getInstance()
        cookies.setCookie(
            "https://media.example.com",
            "session=retained; Max-Age=3600; Path=/; Secure; HttpOnly",
        )

        repeat(3) { attempt ->
            val embedded = open(portal)
            if (attempt == 0) {
                embedded.onBackPressedDispatcher.onBackPressed()
            } else {
                val matches = ArrayList<android.view.View>()
                embedded.window.decorView.findViewsWithText(matches, "Back", android.view.View.FIND_VIEWS_WITH_CONTENT_DESCRIPTION)
                matches.filterIsInstance<android.widget.ImageButton>().single { it.contentDescription == "Back" }.performClick()
            }
            assertFalse(embedded.isFinishing)
            assertFalse(portal.isFinishing)
            assertSame(details, portal.findViewById<android.view.ViewGroup>(android.R.id.content).getChildAt(0))
            assertEquals("Launching site details", details.text)
            assertEquals("session=retained", cookies.getCookie("https://media.example.com"))
            EmbeddedSiteActivity.close()
        }
    }

    // @spec CLIENT-051
    @Test
    fun remoteNavigationAllowsOnlyExactSiteAndIssuerOrigins() {
        val portal = portal()
        val embedded = open(portal)
        val view = embedded.findViewById<android.view.ViewGroup>(android.R.id.content)
            .let { content ->
                fun webView(parent: android.view.ViewGroup): WebView? {
                    for (i in 0 until parent.childCount) {
                        val child = parent.getChildAt(i)
                        if (child is WebView) return child
                        if (child is android.view.ViewGroup) webView(child)?.let { return it }
                    }
                    return null
                }
                webView(content)!!
            }
        val client = shadowOf(view).webViewClient
        for (url in listOf(
            "https://media.example.com/next",
            "https://identity.example.com/login",
            "https://MEDIA.example.com:443/next",
        )) {
            @Suppress("DEPRECATION")
            assertFalse(url, client.shouldOverrideUrlLoading(view, url))
        }
        for (url in listOf(
            "https://media.example.com.evil.test/",
            "https://media.example.com:444/",
            "http://media.example.com/",
            "https://other.example.com/",
        )) {
            @Suppress("DEPRECATION")
            assertTrue(url, client.shouldOverrideUrlLoading(view, url))
            assertEquals(url, shadowOf(embedded).nextStartedActivity.dataString)
        }
        for (url in listOf(
            "javascript:alert(1)", "file:///etc/passwd", "intent://evil", "about:blank",
            "https://user@media.example.com/", "https://media.example.com:99999/",
        )) {
            @Suppress("DEPRECATION")
            assertTrue(url, client.shouldOverrideUrlLoading(view, url))
            assertNull(shadowOf(embedded).nextStartedActivity)
        }
    }

    // @spec CLIENT-087 CLIENT-088 CLIENT-097
    @Test
    fun receivedTitlesAndVisitedHistoryUpdateThePageTitle() {
        val embedded = open(portal())
        val view = generateSequence(listOf<android.view.View>(embedded.window.decorView)) { level ->
            level.flatMap { v -> (v as? android.view.ViewGroup)?.let { g -> (0 until g.childCount).map(g::getChildAt) } ?: emptyList() }
                .ifEmpty { null }
        }.flatten().filterIsInstance<WebView>().first()
        val pageTitle = embedded.window.decorView.findViewWithTag<TextView>("embedded-page-title")
        fun shown() = if (pageTitle.visibility == android.view.View.VISIBLE) pageTitle.text.toString() else null
        val client = shadowOf(view).webViewClient
        val chrome = shadowOf(view).webChromeClient
        client.doUpdateVisitedHistory(view, "https://media.example.com/first", false)
        chrome.onReceivedTitle(view, "First page")
        assertEquals("First page", shown())
        client.doUpdateVisitedHistory(view, "https://media.example.com/first?token=secret#fragment", false)
        assertEquals("First page", shown())
        chrome.onReceivedTitle(view, "media.example.com/first?token=secret#fragment")
        assertNull(shown())
        client.doUpdateVisitedHistory(view, "https://identity.example.com/authorize?code=secret", false)
        assertEquals("Sign in", shown())
        client.doUpdateVisitedHistory(view, "https://other.example.com/private", false)
        assertNull(shown())
    }

    // @spec CLIENT-051
    @Test
    fun postNavigationToUnapprovedOriginIsBlocked() {
        val portal = portal()
        val embedded = open(portal)
        val view = generateSequence(listOf<android.view.View>(embedded.window.decorView)) { level ->
            level.flatMap { v -> (v as? android.view.ViewGroup)?.let { g -> (0 until g.childCount).map(g::getChildAt) } ?: emptyList() }
                .ifEmpty { null }
        }.flatten().filterIsInstance<WebView>().first()
        val client = shadowOf(view).webViewClient
        fun request(url: String, mainFrame: Boolean) = object : android.webkit.WebResourceRequest {
            override fun getUrl() = android.net.Uri.parse(url)
            override fun isForMainFrame() = mainFrame
            override fun isRedirect() = false
            override fun hasGesture() = true
            override fun getMethod() = "POST"
            override fun getRequestHeaders() = emptyMap<String, String>()
        }

        val blocked = client.shouldInterceptRequest(view, request("https://evil.example.com/steal", true))
        assertNotNull(blocked)
        assertEquals(403, blocked!!.statusCode)
        assertEquals(-1, blocked.data.read())
        assertNull(shadowOf(embedded).nextStartedActivity)
        for (url in listOf("https://media.example.com/form", "https://identity.example.com/login")) {
            assertNull(url, client.shouldInterceptRequest(view, request(url, true)))
        }
        assertNull(client.shouldInterceptRequest(view, request("https://cdn.example.com/app.js", false)))
    }

    // @spec CLIENT-053 CLIENT-070
    @Test
    fun hostCloseFinishesOnlyTheEmbeddedActivity() {
        val portal = portal()
        val embedded = open(portal)
        EmbeddedSiteActivity.close()
        shadowOf(Looper.getMainLooper()).idle()
        assertTrue(embedded.isFinishing)
        assertFalse(portal.isFinishing)
        EmbeddedSiteActivity.close()
    }

    // @spec CLIENT-066
    @Test
    fun invalidLaunchIsReportedWithoutReplacingPortalContent() {
        val portal = portal()
        var error: String? = null
        EmbeddedSiteActivity.open(portal, "http://media.example.com/", "https://identity.example.com", "Media",
            { fail("Invalid embedded URL must not open") }, { error = it })
        assertNotNull(error)
        assertNull(shadowOf(portal).nextStartedActivity)
        assertFalse(portal.isFinishing)
    }

    // @spec CLIENT-066 CLIENT-070
    @Test
    fun closingBeforeActivityCreationCancelsTheLaunchInsteadOfShowingALateFrame() {
        val portal = portal()
        var opened = false
        var error: String? = null
        EmbeddedSiteActivity.open(portal, "https://media.example.com/", "https://identity.example.com", "Media",
            { opened = true }, { error = it })
        val intent = shadowOf(portal).nextStartedActivity
        assertFalse(opened)
        EmbeddedSiteActivity.close()
        assertNotNull(error)
        val late = Robolectric.buildActivity(EmbeddedSiteActivity::class.java, intent).setup().get()
        assertTrue(late.isFinishing)
        assertFalse(opened)
        assertFalse(portal.isFinishing)
    }
}
