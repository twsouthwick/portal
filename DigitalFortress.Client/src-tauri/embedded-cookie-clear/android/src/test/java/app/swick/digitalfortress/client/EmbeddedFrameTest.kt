package app.swick.digitalfortress.client

import android.content.res.Configuration
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.os.Looper
import android.view.View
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
    private fun activity(): AppCompatActivity {
        val controller = Robolectric.buildActivity(AppCompatActivity::class.java)
        controller.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
        return controller.setup().get()
    }

    private fun button(view: WebView, text: String): View {
        val matches = ArrayList<View>()
        (view.parent.parent as View).findViewsWithText(
            matches, text, View.FIND_VIEWS_WITH_TEXT or View.FIND_VIEWS_WITH_CONTENT_DESCRIPTION,
        )
        return matches.single { (it is Button && it.text == text) || (it is ImageButton && it.contentDescription == text) }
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

    // @spec CLIENT-064 CLIENT-065 CLIENT-087 CLIENT-088
    @Test
    fun backTraversesHistoryAndTheFrameShowsSanitizedBreadcrumbs() {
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
        EmbeddedFrame.updateBreadcrumbs(
            view, "https://media.example.com/one/two?token=secret#fragment",
            "https://media.example.com", "https://login.example.com",
        )
        val frame = view.parent.parent as LinearLayout
        val breadcrumb = frame.findViewWithTag<TextView>("embedded-breadcrumbs")
        assertEquals("one › two", breadcrumb.text.toString())
        EmbeddedFrame.updateBreadcrumbs(
            view, "https://login.example.com/oidc/authorize?code=secret",
            "https://media.example.com", "https://login.example.com",
        )
        assertEquals("Sign in", breadcrumb.text.toString())
        assertNull(runCatching { button(view, "Return to Digital Fortress") }.getOrNull())
        embedded.onBackPressedDispatcher.onBackPressed()
        assertTrue(embedded.isFinishing)
        assertEquals("session=retained", cookies.getCookie("https://media.example.com"))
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
        val frame = view.parent.parent as LinearLayout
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

                val buttonBackground = back.background as RippleDrawable
                val shape = buttonBackground.getDrawable(0) as GradientDrawable
                val buttonFill = shape.color!!.defaultColor
                fun strokeColor(state: IntArray): Int {
                    val bitmap = Bitmap.createBitmap(64, 64, Bitmap.Config.ARGB_8888)
                    shape.setBounds(0, 0, 64, 64)
                    shape.state = state
                    shape.draw(Canvas(bitmap))
                    return bitmap.getPixel(32, 1)
                }
                val border = strokeColor(intArrayOf())
                val focusedBorder = strokeColor(intArrayOf(android.R.attr.state_focused))
                assertNull(back.backgroundTintList)
                assertTrue(ColorUtils.calculateContrast(back.imageTintList!!.defaultColor, buttonFill) >= 4.5)
                assertNotEquals(border, focusedBorder)
                for (adjacent in listOf(background, buttonFill)) {
                    assertTrue(ColorUtils.calculateContrast(border, adjacent) >= 3.0)
                    assertTrue(ColorUtils.calculateContrast(focusedBorder, adjacent) >= 3.0)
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
        val content = view.parent as View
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

    // @spec CLIENT-097
    @Test
    fun headerIsOneRowWithIconBackNameDividerAndRootPath() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media", "https://media.example.com", "https://login.example.com")
        val frame = view.parent.parent as LinearLayout
        val back = button(view, "Back") as ImageButton
        val header = back.parent as LinearLayout
        assertEquals(LinearLayout.HORIZONTAL, header.orientation)
        assertNotNull(back.drawable)
        assertTrue(back.minimumWidth >= (44 * embedded.resources.displayMetrics.density).toInt())
        assertTrue(back.minimumHeight >= (44 * embedded.resources.displayMetrics.density).toInt())
        val title = frame.findViewWithTag<TextView>("embedded-title")
        val divider = frame.findViewWithTag<TextView>("embedded-divider")
        val breadcrumbs = frame.findViewWithTag<TextView>("embedded-breadcrumbs")
        for (child in listOf(title, divider, breadcrumbs)) assertSame(header, child.parent)
        assertEquals("Media", title.text.toString())
        assertEquals("·", divider.text.toString())
        assertEquals(View.IMPORTANT_FOR_ACCESSIBILITY_NO, divider.importantForAccessibility)
        EmbeddedFrame.updateBreadcrumbs(view, "https://media.example.com/", "https://media.example.com", "https://login.example.com")
        assertEquals("/", breadcrumbs.text.toString())
    }

    // @spec CLIENT-097
    @Test
    fun longSiteNameKeepsBreadcrumbsVisibleOnNarrowHeader() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(
            embedded,
            view,
            "A very long site name that would otherwise fill the entire header",
            "https://media.example.com",
            "https://login.example.com",
        )
        val back = button(view, "Back") as ImageButton
        val header = back.parent as LinearLayout
        val title = header.findViewWithTag<TextView>("embedded-title")
        val breadcrumbs = header.findViewWithTag<TextView>("embedded-breadcrumbs")
        EmbeddedFrame.updateBreadcrumbs(
            view,
            "https://media.example.com/library/movies",
            "https://media.example.com",
            "https://login.example.com",
        )

        val width = (320 * embedded.resources.displayMetrics.density).toInt()
        header.measure(
            View.MeasureSpec.makeMeasureSpec(width, View.MeasureSpec.EXACTLY),
            View.MeasureSpec.makeMeasureSpec(0, View.MeasureSpec.UNSPECIFIED),
        )
        header.layout(0, 0, width, header.measuredHeight)

        assertTrue(title.measuredWidth > 0)
        assertTrue(breadcrumbs.measuredWidth > 0)
    }

    // @spec CLIENT-095 CLIENT-096
    @Test
    fun spinnerHidesTheSiteUntilFirstLoadEndsThenProgressTracksLaterLoads() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media")
        val frame = view.parent.parent as LinearLayout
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
}
