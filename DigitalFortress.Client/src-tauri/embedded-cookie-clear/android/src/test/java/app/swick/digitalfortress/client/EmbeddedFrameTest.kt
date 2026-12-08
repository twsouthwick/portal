package app.swick.digitalfortress.client

import android.content.res.Configuration
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.os.Looper
import android.view.View
import android.view.MotionEvent
import android.webkit.CookieManager
import android.webkit.WebView
import android.widget.Button
import android.widget.ImageButton
import android.widget.ProgressBar
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import androidx.core.graphics.ColorUtils
import androidx.core.graphics.Insets
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import androidx.swiperefreshlayout.widget.SwipeRefreshLayout
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], manifest = Config.NONE)
class EmbeddedFrameTest {
    // @spec CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-129
    @Test
    fun nativeTabOverviewHasNamedSelectionCloseCatalogAndCloseAllControls() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        var catalog = 0
        var closed = 0
        var all = 0
        var selected: String? = null
        var closedId: String? = null
        EmbeddedFrame.attach(
            embedded, view, "Media", "https://media.example.com", "https://identity.example.com",
            returnToDigitalFortress = { catalog++ }, closeTab = { closed++ }, closeAllTabs = { all++ },
        )
        EmbeddedFrame.updateTabs(view, listOf(TabInfo("managed:media", "Media"), TabInfo("personal:media", "Personal media")),
            "managed:media", { selected = it }, { closedId = it })
        val strip = (view.parent.parent.parent as View).findViewWithTag<android.widget.ScrollView>("embedded-tabs")
        assertNotNull(strip)
        assertEquals(View.GONE, strip.visibility)
        val switcher = button(view, "Open tabs (2)")
        assertTrue(switcher is ImageButton)
        assertNotNull((switcher as ImageButton).drawable)
        button(view, "Open tabs (2)").performClick()
        assertEquals(View.VISIBLE, strip.visibility)
        assertTrue(button(view, "Select Media").isSelected)
        assertFalse(button(view, "Select Personal media").isSelected)
        assertTrue(button(view, "Select Personal media").isFocusable)
        assertTrue(button(view, "Close Media").isFocusable)
        button(view, "Select Personal media").performClick()
        assertEquals("personal:media", selected)
        button(view, "Close Media").performClick()
        assertEquals("managed:media", closedId)
        button(view, "Catalog").performClick()
        assertEquals(1, catalog)
        button(view, "Close").performClick()
        assertEquals(1, closed)
        button(view, "Close all").performClick()
        assertEquals(1, all)
    }

    private fun activity(): AppCompatActivity {
        val controller = Robolectric.buildActivity(AppCompatActivity::class.java)
        controller.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
        return controller.setup().get()
    }

    // @spec CLIENT-126 CLIENT-134
    @Test
    fun overviewUsesTheEntireContentHeightAndDismissalRestoresTheRefreshContainer() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media", closeAllTabs = {})
        EmbeddedFrame.updateTabs(view, listOf(TabInfo("managed:media", "Media")), "managed:media", {}, {})
        val frame = view.parent.parent.parent as LinearLayout
        val overview = frame.findViewWithTag<View>("embedded-tabs")
        val refresh = frame.findViewWithTag<SwipeRefreshLayout>("embedded-pull-refresh")
        fun layout() {
            frame.measure(
                View.MeasureSpec.makeMeasureSpec(400, View.MeasureSpec.EXACTLY),
                View.MeasureSpec.makeMeasureSpec(800, View.MeasureSpec.EXACTLY),
            )
            frame.layout(0, 0, 400, 800)
        }
        layout()
        val contentHeight = refresh.height
        assertTrue(contentHeight > 0)
        val loadedUrl = shadowOf(view).lastLoadedUrl
        button(view, "Open tabs (1)").performClick()
        layout()
        assertEquals(View.GONE, refresh.visibility)
        assertEquals(contentHeight, overview.height)
        assertEquals(frame.height - frame.paddingBottom, overview.bottom)
        embedded.onBackPressedDispatcher.onBackPressed()
        layout()
        assertEquals(View.GONE, overview.visibility)
        assertEquals(View.VISIBLE, refresh.visibility)
        assertEquals(contentHeight, refresh.height)
        assertTrue(button(view, "Open tabs (1)").hasFocus())
        assertEquals(loadedUrl, shadowOf(view).lastLoadedUrl)
        assertEquals(0, shadowOf(view).reloadInvocations)
    }

    private fun button(view: WebView, text: String): View {
        val matches = ArrayList<View>()
        (view.parent.parent.parent as View).findViewsWithText(
            matches, text, View.FIND_VIEWS_WITH_TEXT or View.FIND_VIEWS_WITH_CONTENT_DESCRIPTION,
        )
        return matches.single {
            (it is Button && (it.text == text || it.contentDescription == text)) ||
                (it is ImageButton && it.contentDescription == text)
        }
    }

    // @spec CLIENT-064
    @Test
    fun platformBackUsesRemoteHistoryThenFinishesOnlyTheEmbeddedActivity() {
        val digitalFortress = activity()
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media")

        shadowOf(view).pushEntryToHistory("https://media.example.com/first")
        shadowOf(view).pushEntryToHistory("https://media.example.com/second")
        embedded.onBackPressedDispatcher.onBackPressed()
        assertEquals("https://media.example.com/first", view.url)
        assertFalse(embedded.isFinishing)
        embedded.onBackPressedDispatcher.onBackPressed()
        assertTrue(embedded.isFinishing)
        assertFalse(digitalFortress.isFinishing)
    }

    private fun shownTitle(header: View): String? {
        val pageTitle = header.findViewWithTag<TextView>("embedded-page-title")
        val divider = header.findViewWithTag<TextView>("embedded-divider")
        assertEquals(pageTitle.visibility, divider.visibility)
        return if (pageTitle.visibility == View.VISIBLE) pageTitle.text.toString() else null
    }

    // @spec CLIENT-064 CLIENT-065 CLIENT-087 CLIENT-088
    @Test
    fun backTraversesHistoryAndTheFrameShowsOnlyTheSitePageTitle() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(
            embedded, view, "Media",
            "https://media.example.com", "https://login.example.com",
        )
        shadowOf(view).pushEntryToHistory("https://media.example.com/first")
        shadowOf(view).pushEntryToHistory("https://media.example.com/second")
        val cookies = CookieManager.getInstance()
        cookies.setCookie("https://media.example.com", "session=retained")
        button(view, "Back").performClick()
        assertEquals("https://media.example.com/first", view.url)
        assertFalse(embedded.isFinishing)
        val frame = view.parent.parent.parent as LinearLayout
        EmbeddedFrame.updateTitle(view, "https://media.example.com/one?token=secret", "Library")
        assertEquals("Library", shownTitle(frame))
        EmbeddedFrame.updateTitle(view, "https://login.example.com/oidc/authorize?code=secret", "Acme login")
        assertEquals("Sign in", shownTitle(frame))
        EmbeddedFrame.updateTitle(view, "https://other.example.com/private", "Private")
        assertNull(shownTitle(frame))
        assertNull(runCatching { button(view, "Return to Digital Fortress") }.getOrNull())
        embedded.onBackPressedDispatcher.onBackPressed()
        assertTrue(embedded.isFinishing)
        assertEquals("session=retained", cookies.getCookie("https://media.example.com"))
    }

    // @spec CLIENT-122
    @Test
    fun homeLoadsTheOriginalSiteAndCloseReturnsToTheLaunchingScreen() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(
            embedded, view, "Media",
            "https://media.example.com/start", "https://login.example.com",
        )
        shadowOf(view).pushEntryToHistory("https://media.example.com/first")
        shadowOf(view).pushEntryToHistory("https://media.example.com/second")

        button(view, "Home").performClick()
        EmbeddedFrame.loadStarted(view, "https://media.example.com/start")
        EmbeddedFrame.loadFinished(view, "https://media.example.com/start")
        assertEquals("https://media.example.com/start", view.url)
        assertFalse(view.canGoBack())
        val header = button(view, "Back").parent as LinearLayout
        assertTrue(header.getChildAt(header.childCount - 1) === button(view, "Close"))
        assertTrue(button(view, "Home").minimumWidth >= 44)
        assertTrue(button(view, "Close").minimumWidth >= 44)

        button(view, "Close").performClick()
        assertTrue(embedded.isFinishing)
    }

    // @spec CLIENT-123
    @Test
    fun refreshReloadsTheCurrentPageWithoutClearingHistoryOrCookies() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com/start")
        shadowOf(view).pushEntryToHistory("https://media.example.com/first")
        shadowOf(view).pushEntryToHistory("https://media.example.com/second")
        CookieManager.getInstance().setCookie("https://media.example.com", "refreshSession=retained")
        EmbeddedFrame.loadFinished(view)

        button(view, "Refresh").performClick()
        assertEquals(1, shadowOf(view).reloadInvocations)
        assertEquals("https://media.example.com/second", view.url)
        assertTrue(view.canGoBack())
        assertEquals("refreshSession=retained", CookieManager.getInstance().getCookie("https://media.example.com"))
        val refresh = button(view, "Refresh")
        val header = refresh.parent as LinearLayout
        assertSame(button(view, "Home"), header.getChildAt(header.indexOfChild(refresh) - 1))
        assertTrue(refresh.minimumWidth >= 44)
        assertTrue(refresh.minimumHeight >= 44)
        EmbeddedFrame.loadFinished(view)
        button(view, "Back").performClick()
        assertEquals("https://media.example.com/first", view.url)
    }

    // @spec CLIENT-124
    @Test
    fun pullRefreshRequiresATopDownwardCompletedGestureAndAnIdlePage() {
        for (gesture in listOf("down", "short", "up", "horizontal", "cancelled", "scrolled", "loading")) {
            val embedded = activity()
            val view = object : WebView(embedded) {
                override fun canScrollVertically(direction: Int): Boolean = gesture == "scrolled" && direction < 0
            }
            embedded.setContentView(view)
            EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com/start")
            shadowOf(view).pushEntryToHistory("https://media.example.com/current")
            EmbeddedFrame.loadFinished(view)
            if (gesture == "loading") EmbeddedFrame.loadStarted(view)
            val frame = button(view, "Back").parent.parent as View
            val pull = frame.findViewWithTag<SwipeRefreshLayout>("embedded-pull-refresh")
            val width = 400
            val height = 800
            pull.measure(
                View.MeasureSpec.makeMeasureSpec(width, View.MeasureSpec.EXACTLY),
                View.MeasureSpec.makeMeasureSpec(height, View.MeasureSpec.EXACTLY),
            )
            pull.layout(0, 0, width, height)
            val time = android.os.SystemClock.uptimeMillis()
            fun touch(action: Int, x: Float, y: Float, offset: Long) {
                val event = MotionEvent.obtain(time, time + offset, action, x, y, 0)
                pull.dispatchTouchEvent(event)
                event.recycle()
            }
            touch(MotionEvent.ACTION_DOWN, 20f, 20f, 0)
            touch(MotionEvent.ACTION_MOVE, if (gesture == "horizontal") 350f else 20f, 40f, 20)
            val endY = when (gesture) {
                "short" -> 60f
                "up" -> 0f
                else -> 700f
            }
            touch(MotionEvent.ACTION_MOVE, if (gesture == "horizontal") 350f else 20f, endY, 40)
            touch(if (gesture == "cancelled") MotionEvent.ACTION_CANCEL else MotionEvent.ACTION_UP, 20f, endY, 60)
            assertEquals(gesture, gesture == "down", pull.isRefreshing)
            if (pull.isRefreshing) {
                // Robolectric does not deliver the native indicator's animation-end callback.
                val indicator = (0 until pull.childCount).map { pull.getChildAt(it) }.single { it.animation != null }
                indicator.javaClass.getMethod("onAnimationEnd").apply { isAccessible = true }.invoke(indicator)
            }
            assertEquals(gesture, if (gesture == "down") 1 else 0, shadowOf(view).reloadInvocations)
            EmbeddedFrame.loadFinished(view)
            assertFalse(pull.isRefreshing)
        }
    }

    // @spec CLIENT-124
    @Test
    fun pendingPullIsCancelledIfItsTabOrEligibilityChangesBeforeTheIndicatorSettles() {
        for (change in listOf("loading", "scrolled", "hidden")) {
            val embedded = activity()
            var scrolled = false
            val view = object : WebView(embedded) {
                override fun canScrollVertically(direction: Int) = scrolled && direction < 0
            }
            embedded.setContentView(view)
            EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com")
            shadowOf(view).pushEntryToHistory("https://media.example.com/current")
            EmbeddedFrame.loadFinished(view)
            val frame = view.parent.parent.parent as View
            val pull = frame.findViewWithTag<SwipeRefreshLayout>("embedded-pull-refresh")
            pull.measure(
                View.MeasureSpec.makeMeasureSpec(400, View.MeasureSpec.EXACTLY),
                View.MeasureSpec.makeMeasureSpec(800, View.MeasureSpec.EXACTLY),
            )
            pull.layout(0, 0, 400, 800)
            val time = android.os.SystemClock.uptimeMillis()
            fun touch(action: Int, y: Float, offset: Long) {
                val event = MotionEvent.obtain(time, time + offset, action, 20f, y, 0)
                pull.dispatchTouchEvent(event)
                event.recycle()
            }
            touch(MotionEvent.ACTION_DOWN, 20f, 0)
            touch(MotionEvent.ACTION_MOVE, 40f, 20)
            touch(MotionEvent.ACTION_MOVE, 700f, 40)
            touch(MotionEvent.ACTION_UP, 700f, 60)
            assertTrue(pull.isRefreshing)
            when (change) {
                "loading" -> EmbeddedFrame.loadStarted(view, "https://media.example.com/next")
                "scrolled" -> scrolled = true
                "hidden" -> frame.visibility = View.GONE
            }
            val indicator = (0 until pull.childCount).map { pull.getChildAt(it) }.single { it.animation != null }
            indicator.javaClass.getMethod("onAnimationEnd").apply { isAccessible = true }.invoke(indicator)
            assertEquals(change, 0, shadowOf(view).reloadInvocations)
            assertFalse(change, pull.isRefreshing)
        }
    }

    // @spec CLIENT-096 CLIENT-124
    @Test
    fun stalePageCompletionDoesNotFinishTheCurrentNavigation() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com")
        EmbeddedFrame.loadFinished(view)
        val frame = view.parent.parent.parent as View
        val pull = frame.findViewWithTag<SwipeRefreshLayout>("embedded-pull-refresh")
        val progress = frame.findViewWithTag<ProgressBar>("embedded-progress")
        val first = "https://media.example.com/home"
        val next = "https://media.example.com/redirect"
        EmbeddedFrame.loadStarted(view, first)
        EmbeddedFrame.loadStarted(view, next)
        pull.isRefreshing = true
        EmbeddedFrame.loadFinished(view, first)
        assertTrue(pull.isRefreshing)
        assertEquals(View.VISIBLE, progress.visibility)
        assertTrue(pull.canChildScrollUp())
        EmbeddedFrame.loadFinished(view, next)
        assertFalse(pull.isRefreshing)
        assertNotEquals(View.VISIBLE, progress.visibility)
        assertFalse(pull.canChildScrollUp())
    }

    // @spec CLIENT-123 CLIENT-066
    @Test
    fun failedRefreshReportsAnErrorAndCanBeRetried() {
        val embedded = activity()
        var fail = true
        val view = object : WebView(embedded) {
            override fun reload() {
                if (fail) throw IllegalStateException("Reload unavailable")
                super.reload()
            }
        }
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com/start")
        EmbeddedFrame.loadFinished(view)
        button(view, "Refresh").performClick()
        assertEquals("Could not refresh the page. Please try again.", org.robolectric.shadows.ShadowToast.getTextOfLatestToast())
        assertEquals(0, shadowOf(view).reloadInvocations)
        fail = false
        button(view, "Refresh").performClick()
        assertEquals(1, shadowOf(view).reloadInvocations)
    }

    // @spec CLIENT-064 CLIENT-065 CLIENT-122
    @Test
    fun backReturnsToDigitalFortressWhileHomeIsPending() {
        for (platformBack in listOf(false, true)) {
            val digitalFortress = activity()
            val embedded = activity()
            val view = WebView(embedded)
            embedded.setContentView(view)
            EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com/start")
            shadowOf(view).pushEntryToHistory("https://media.example.com/first")
            shadowOf(view).pushEntryToHistory("https://media.example.com/second")
            CookieManager.getInstance().setCookie("https://media.example.com", "session=retained")

            button(view, "Home").performClick()
            EmbeddedFrame.loadFinished(view, "https://media.example.com/second")
            if (platformBack) {
                EmbeddedFrame.loadStarted(view, "https://media.example.com/redirect")
                embedded.onBackPressedDispatcher.onBackPressed()
            } else {
                button(view, "Back").performClick()
            }
            assertTrue(embedded.isFinishing)
            assertFalse(digitalFortress.isFinishing)
            assertEquals("https://media.example.com/start", view.url)
            assertEquals("session=retained", CookieManager.getInstance().getCookie("https://media.example.com"))
        }
    }

    // @spec CLIENT-064 CLIENT-122
    @Test
    fun homeRedirectDiscardsOldHistoryOnlyWhenTheCurrentLoadFinishes() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com/start")
        shadowOf(view).pushEntryToHistory("https://media.example.com/first")
        shadowOf(view).pushEntryToHistory("https://media.example.com/second")

        button(view, "Home").performClick()
        EmbeddedFrame.loadFinished(view, "https://media.example.com/second")
        assertEquals("https://media.example.com/start", view.url)
        assertTrue(EmbeddedFrame.isHomePending(view))

        EmbeddedFrame.loadStarted(view, "https://media.example.com/start")
        EmbeddedFrame.loadStarted(view, "https://media.example.com/redirect")
        EmbeddedFrame.loadFinished(view, "https://media.example.com/start")
        assertTrue(EmbeddedFrame.isHomePending(view))
        shadowOf(view).pushEntryToHistory("https://media.example.com/redirect")
        EmbeddedFrame.loadFinished(view, "https://media.example.com/redirect")
        assertFalse(view.canGoBack())
        embedded.onBackPressedDispatcher.onBackPressed()
        assertTrue(embedded.isFinishing)
    }

    // @spec CLIENT-064 CLIENT-122
    @Test
    fun normalizedHomeAndDirectRedirectCompletionRestoreNormalBackNavigation() {
        for (destination in listOf("https://media.example.com/", "https://media.example.com/landing")) {
            val embedded = activity()
            val view = WebView(embedded)
            embedded.setContentView(view)
            EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com")
            shadowOf(view).pushEntryToHistory("https://media.example.com/old")
            button(view, "Home").performClick()
            // Android may normalize the URL or start directly at a redirect destination.
            EmbeddedFrame.loadStarted(view, destination)
            shadowOf(view).pushEntryToHistory(destination)
            EmbeddedFrame.loadFinished(view, destination)
            assertFalse(EmbeddedFrame.isHomePending(view))
            assertFalse(view.canGoBack())

            // Robolectric clears the current entry too; Android retains it.
            shadowOf(view).pushEntryToHistory(destination)
            shadowOf(view).pushEntryToHistory("https://media.example.com/next")
            button(view, "Back").performClick()
            assertEquals(destination, view.url)
            assertFalse(embedded.isFinishing)
            embedded.onBackPressedDispatcher.onBackPressed()
            assertTrue(embedded.isFinishing)
        }
    }

    // @spec CLIENT-087 CLIENT-088
    @Test
    fun pageTitleIsNormalizedAndDoesNotOutliveTheNextLoad() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com", "https://login.example.com")
        val frame = view.parent.parent.parent as LinearLayout
        val page = "https://media.example.com/movies"
        EmbeddedFrame.updateTitle(view, page, "  Movies\n\t\u0007–  Media ")
        assertEquals("Movies – Media", shownTitle(frame))
        for (placeholder in listOf(" \n ", page, "media.example.com/movies")) {
            EmbeddedFrame.updateTitle(view, page, placeholder)
            assertNull(placeholder, shownTitle(frame))
        }
        EmbeddedFrame.updateTitle(view, page, "a".repeat(80))
        assertEquals("a".repeat(80), shownTitle(frame))
        EmbeddedFrame.updateTitle(view, page, "é".repeat(81))
        assertEquals("é".repeat(79) + "…", shownTitle(frame))

        EmbeddedFrame.updateTitle(view, page, "First")
        EmbeddedFrame.loadStarted(view)
        EmbeddedFrame.updateTitle(view, page, null)
        assertEquals("First", shownTitle(frame))
        EmbeddedFrame.loadFinished(view)
        EmbeddedFrame.updateTitle(view, "https://media.example.com/next", null)
        assertNull(shownTitle(frame))
        EmbeddedFrame.loadStarted(view)
        EmbeddedFrame.updateTitle(view, "https://media.example.com/next", "Second")
        EmbeddedFrame.loadFinished(view)
        assertEquals("Second", shownTitle(frame))
    }

    // @spec CLIENT-055 CLIENT-063
    @Suppress("DEPRECATION")
    @Test
    @GraphicsMode(GraphicsMode.Mode.NATIVE)
    fun frameKeepsNeutralReadableControlsWhenTheSystemThemeChanges() {
        val embedded = activity()
        val original = Configuration(embedded.resources.configuration)
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media")
        val frame = view.parent.parent.parent as LinearLayout
        val title = frame.findViewWithTag<TextView>("embedded-title")
        val back = button(view, "Back") as ImageButton
        val backgrounds = mutableListOf<Int>()

        try {
            for (mode in listOf(Configuration.UI_MODE_NIGHT_NO, Configuration.UI_MODE_NIGHT_YES)) {
                val config = Configuration(original)
                config.uiMode = (config.uiMode and Configuration.UI_MODE_NIGHT_MASK.inv()) or mode
                embedded.resources.updateConfiguration(config, embedded.resources.displayMetrics)
                frame.dispatchConfigurationChanged(config)

                val background = (frame.background as ColorDrawable).color
                backgrounds.add(background)
                assertEquals(Color.red(background), Color.green(background))
                assertEquals(Color.green(background), Color.blue(background))
                assertTrue(ColorUtils.calculateContrast(title.currentTextColor, background) >= 4.5)

                // @spec CLIENT-097 — Back has no fill or border at rest; focus still shows a ring.
                val size = (44 * embedded.resources.displayMetrics.density).toInt()
                fun pixels(drawable: android.graphics.drawable.Drawable, state: IntArray): Bitmap {
                    val bitmap = Bitmap.createBitmap(size, size, Bitmap.Config.ARGB_8888)
                    bitmap.eraseColor(background)
                    drawable.setBounds(0, 0, size, size)
                    drawable.state = state
                    drawable.draw(Canvas(bitmap))
                    return bitmap
                }
                val rest = pixels(back.background, intArrayOf(android.R.attr.state_enabled))
                for ((x, y) in listOf(size / 2 to size / 2, size / 2 to 1, 1 to size / 2)) {
                    assertEquals(background, rest.getPixel(x, y))
                }
                val ring = (back.background as android.graphics.drawable.LayerDrawable).getDrawable(0)
                val focused = pixels(ring, intArrayOf(android.R.attr.state_enabled, android.R.attr.state_focused))
                assertTrue(ColorUtils.calculateContrast(focused.getPixel(size / 2, 1), background) >= 3.0)
                assertEquals(background, focused.getPixel(size / 2, size / 2))
                assertNull(back.backgroundTintList)
                assertTrue(ColorUtils.calculateContrast(back.imageTintList!!.defaultColor, background) >= 4.5)
                for (action in listOf("Home", "Refresh", "Close")) {
                    val icon = (button(view, action) as ImageButton).drawable
                    val bitmap = pixels(icon, intArrayOf(android.R.attr.state_enabled))
                    val iconColors = (0 until size).flatMap { x ->
                        (0 until size).map { y -> bitmap.getPixel(x, y) }
                    }.filter { it != background }
                    assertTrue(action, iconColors.any { ColorUtils.calculateContrast(it, background) >= 4.5 })
                }
            }
            assertTrue(ColorUtils.calculateLuminance(backgrounds[0]) > ColorUtils.calculateLuminance(backgrounds[1]))
        } finally {
            embedded.resources.updateConfiguration(original, embedded.resources.displayMetrics)
        }
    }

    // @spec CLIENT-063
    @Test
    fun frameReservesSpaceAboveTheRemotePageAtNarrowWidths() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "A long manifest site name")
        shadowOf(Looper.getMainLooper()).idle()
        val content = view.parent.parent as View
        val frame = content.parent as LinearLayout
        val width = (320 * embedded.resources.displayMetrics.density).toInt()
        val height = (640 * embedded.resources.displayMetrics.density).toInt()
        frame.measure(
            View.MeasureSpec.makeMeasureSpec(width, View.MeasureSpec.EXACTLY),
            View.MeasureSpec.makeMeasureSpec(height, View.MeasureSpec.EXACTLY),
        )
        frame.layout(0, 0, width, height)
        assertTrue(frame.getChildAt(0).bottom <= content.top)
        assertTrue(content.height > 0)
        assertTrue(content.bottom <= frame.height)
        assertTrue(button(view, "Back").width > 0)
        assertNull(runCatching { button(view, "Return to Digital Fortress") }.getOrNull())
        ViewCompat.dispatchApplyWindowInsets(frame, WindowInsetsCompat.Builder()
            .setInsets(WindowInsetsCompat.Type.systemBars(), Insets.of(0, 24, 0, 16))
            .build())
        frame.measure(
            View.MeasureSpec.makeMeasureSpec(width, View.MeasureSpec.EXACTLY),
            View.MeasureSpec.makeMeasureSpec(height, View.MeasureSpec.EXACTLY),
        )
        frame.layout(0, 0, width, height)
        assertEquals(24, frame.paddingTop)
        assertTrue(frame.getChildAt(0).top >= 24)
        assertTrue(content.bottom <= height - 16)
    }

    private fun measureHeader(view: WebView, widthDp: Int): LinearLayout {
        val header = button(view, "Back").parent as LinearLayout
        val width = (widthDp * view.resources.displayMetrics.density).toInt()
        header.measure(
            View.MeasureSpec.makeMeasureSpec(width, View.MeasureSpec.EXACTLY),
            View.MeasureSpec.makeMeasureSpec(0, View.MeasureSpec.UNSPECIFIED),
        )
        header.layout(0, 0, width, header.measuredHeight)
        return header
    }

    private fun naturalWidth(text: TextView): Int {
        text.measure(View.MeasureSpec.UNSPECIFIED, View.MeasureSpec.UNSPECIFIED)
        return text.measuredWidth
    }

    // @spec CLIENT-097
    @Test
    fun headerIsOneRowWithIconBackNameAndPageTitle() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com", "https://login.example.com")
        val back = button(view, "Back") as ImageButton
        val header = back.parent as LinearLayout
        assertEquals(LinearLayout.HORIZONTAL, header.orientation)
        assertNotNull(back.drawable)
        assertTrue(back.minimumWidth >= (44 * embedded.resources.displayMetrics.density).toInt())
        assertTrue(back.minimumHeight >= (44 * embedded.resources.displayMetrics.density).toInt())
        val title = header.findViewWithTag<TextView>("embedded-title")
        val divider = header.findViewWithTag<TextView>("embedded-divider")
        val pageTitle = header.findViewWithTag<TextView>("embedded-page-title")
        assertEquals("Media", title.text.toString())
        assertEquals("·", divider.text.toString())
        assertEquals(View.IMPORTANT_FOR_ACCESSIBILITY_NO, divider.importantForAccessibility)
        assertNull(shownTitle(header))
        EmbeddedFrame.updateTitle(view, "https://media.example.com/", "Home")
        assertEquals("Home", shownTitle(header))

        measureHeader(view, 360)
        val gap = (24 * embedded.resources.displayMetrics.density).toInt()
        assertEquals(naturalWidth(title), title.width)
        assertTrue(divider.left - title.right < gap)
        assertTrue(pageTitle.left >= divider.right)
    }

    // @spec CLIENT-097
    @Test
    fun pageTitleTruncatesBeforeTheSiteName() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media library", "https://media.example.com", "https://login.example.com")
        val header = button(view, "Back").parent as LinearLayout
        val title = header.findViewWithTag<TextView>("embedded-title")
        val pageTitle = header.findViewWithTag<TextView>("embedded-page-title")
        EmbeddedFrame.updateTitle(
            view, "https://media.example.com/library",
            "A very long page title that cannot possibly fit beside the site name",
        )
        val natural = naturalWidth(title)
        measureHeader(view, 360)
        assertEquals(natural, title.width)
        assertTrue(pageTitle.width > 0)
        assertTrue(pageTitle.right <= header.width - header.paddingRight)

        title.text = "A very long site name that would otherwise fill the entire narrow header row".repeat(4)
        val longNatural = naturalWidth(title)
        measureHeader(view, 320)
        assertTrue(title.width in 1 until longNatural)
        assertTrue(pageTitle.right <= header.width - header.paddingRight)
    }

    // @spec CLIENT-097
    @Test
    fun dividerDoesNotShrinkASiteNameThatFitsOnItsOwn() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "A moderately long site name", "https://media.example.com", "https://login.example.com")
        val header = button(view, "Back").parent as LinearLayout
        val name = header.findViewWithTag<TextView>("embedded-title")
        val divider = header.findViewWithTag<TextView>("embedded-divider")
        val pageTitle = header.findViewWithTag<TextView>("embedded-page-title")
        EmbeddedFrame.updateTitle(view, "https://media.example.com/library", "Library")
        val nameWidth = naturalWidth(name)
        divider.measure(View.MeasureSpec.UNSPECIFIED, View.MeasureSpec.UNSPECIFIED)
        val naturalDividerWidth = divider.measuredWidth
        val back = button(view, "Back")
        val fixedWidth = header.paddingLeft + header.paddingRight + back.layoutParams.width +
            button(view, "Home").layoutParams.width + button(view, "Refresh").layoutParams.width +
            button(view, "Close").layoutParams.width +
            (back.layoutParams as LinearLayout.LayoutParams).marginEnd
        val constrainedRowWidth = nameWidth + naturalDividerWidth / 2
        val headerWidth = fixedWidth + constrainedRowWidth
        header.measure(
            View.MeasureSpec.makeMeasureSpec(headerWidth, View.MeasureSpec.EXACTLY),
            View.MeasureSpec.makeMeasureSpec(0, View.MeasureSpec.UNSPECIFIED),
        )
        header.layout(0, 0, headerWidth, header.measuredHeight)

        assertEquals(nameWidth, name.width)
        assertTrue(divider.width < naturalDividerWidth)
        assertTrue(pageTitle.right <= header.width - header.paddingRight)
    }

    // @spec CLIENT-095 CLIENT-096
    @Test
    fun spinnerHidesTheSiteUntilFirstLoadEndsThenProgressTracksLaterLoads() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media")
        val frame = view.parent.parent.parent as LinearLayout
        val spinner = frame.findViewWithTag<ProgressBar>("embedded-spinner")
        val progress = frame.findViewWithTag<ProgressBar>("embedded-progress")
        assertTrue(spinner.isIndeterminate)
        assertTrue(progress.isIndeterminate)
        assertNotNull(spinner.contentDescription)
        assertNotNull(progress.contentDescription)
        assertEquals(View.VISIBLE, spinner.visibility)
        assertEquals(View.INVISIBLE, view.visibility)
        assertNotEquals(View.VISIBLE, progress.visibility)

        EmbeddedFrame.loadStarted(view)
        assertNotEquals(View.VISIBLE, progress.visibility)
        EmbeddedFrame.loadFinished(view)
        assertEquals(View.GONE, spinner.visibility)
        assertEquals(View.VISIBLE, view.visibility)
        assertNotEquals(View.VISIBLE, progress.visibility)

        EmbeddedFrame.loadStarted(view)
        assertEquals(View.VISIBLE, progress.visibility)
        assertEquals(View.GONE, spinner.visibility)
        EmbeddedFrame.loadFinished(view)
        assertNotEquals(View.VISIBLE, progress.visibility)
    }

    // @spec CLIENT-096
    @Test
    @GraphicsMode(GraphicsMode.Mode.NATIVE)
    fun progressBarDrawsAVisibleFullHeightBarInTheFocusColor() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media")
        val frame = view.parent.parent.parent as LinearLayout
        val progress = frame.findViewWithTag<ProgressBar>("embedded-progress")
        val tint = progress.indeterminateTintList!!.defaultColor
        EmbeddedFrame.loadFinished(view)
        EmbeddedFrame.loadStarted(view)
        val width = (320 * embedded.resources.displayMetrics.density).toInt()
        val height = (640 * embedded.resources.displayMetrics.density).toInt()
        frame.measure(
            View.MeasureSpec.makeMeasureSpec(width, View.MeasureSpec.EXACTLY),
            View.MeasureSpec.makeMeasureSpec(height, View.MeasureSpec.EXACTLY),
        )
        frame.layout(0, 0, width, height)
        assertTrue(progress.height >= 1)
        shadowOf(Looper.getMainLooper()).idleFor(java.time.Duration.ofMillis(600))
        val bitmap = Bitmap.createBitmap(progress.width, progress.height, Bitmap.Config.ARGB_8888)
        progress.draw(Canvas(bitmap))
        val filled = (0 until bitmap.width).count { x ->
            (0 until bitmap.height).all { y -> bitmap.getPixel(x, y) == tint }
        }
        assertTrue("bar covers $filled of ${bitmap.width} columns", filled >= bitmap.width / 5)
    }
}
