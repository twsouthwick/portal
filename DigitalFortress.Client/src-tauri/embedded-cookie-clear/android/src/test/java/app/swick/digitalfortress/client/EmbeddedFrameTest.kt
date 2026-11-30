package app.swick.digitalfortress.client

import android.os.Looper
import android.view.View
import android.webkit.CookieManager
import android.webkit.WebView
import android.widget.Button
import android.widget.LinearLayout
import androidx.appcompat.app.AppCompatActivity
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

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], manifest = Config.NONE)
class EmbeddedFrameTest {
    private fun activity(): AppCompatActivity {
        val controller = Robolectric.buildActivity(AppCompatActivity::class.java)
        controller.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
        return controller.setup().get()
    }

    private fun button(view: WebView, text: String): Button {
        val matches = ArrayList<View>()
        (view.parent.parent as View).findViewsWithText(matches, text, View.FIND_VIEWS_WITH_TEXT)
        return matches.filterIsInstance<Button>().single { it.text == text }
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

    // @spec CLIENT-064 CLIENT-065
    @Test
    fun buttonsGoBackOrReturnImmediatelyWithoutClearingCookies() {
        val embedded = activity()
        val view = WebView(embedded)
        embedded.setContentView(view)
        EmbeddedFrame.attach(embedded, view, "Media")
        shadowOf(view).pushEntryToHistory("https://media.example.com/first")
        shadowOf(view).pushEntryToHistory("https://media.example.com/second")
        val cookies = CookieManager.getInstance()
        cookies.setCookie("https://media.example.com", "session=retained")
        button(view, "Back").performClick()
        assertEquals("https://media.example.com/first", view.url)
        assertFalse(embedded.isFinishing)
        shadowOf(view).pushEntryToHistory("https://media.example.com/third")
        button(view, "Return to Digital Fortress").performClick()
        assertEquals("https://media.example.com/third", view.url)
        assertTrue(embedded.isFinishing)
        assertEquals("session=retained", cookies.getCookie("https://media.example.com"))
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
        assertTrue(button(view, "Return to Digital Fortress").right <= width)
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
}
