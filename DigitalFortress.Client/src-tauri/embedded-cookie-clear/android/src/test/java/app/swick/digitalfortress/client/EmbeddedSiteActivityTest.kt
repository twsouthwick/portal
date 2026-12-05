package app.swick.digitalfortress.client

import android.os.Looper
import android.webkit.CookieManager
import android.webkit.WebView
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], manifest = Config.NONE)
class EmbeddedSiteActivityTest {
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

    // @spec CLIENT-064 CLIENT-065 CLIENT-070 CLIENT-105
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
            assertTrue(embedded.isFinishing)
            assertFalse(portal.isFinishing)
            assertSame(details, portal.findViewById<android.view.ViewGroup>(android.R.id.content).getChildAt(0))
            assertEquals("Launching site details", details.text)
            assertEquals("session=retained", cookies.getCookie("https://media.example.com"))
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
