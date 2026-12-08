package app.swick.digitalfortress.client

import android.view.WindowManager
import android.webkit.WebView
import androidx.appcompat.app.AppCompatActivity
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
import org.robolectric.shadows.ShadowActivity
import org.robolectric.shadows.ShadowWebView

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [32, 33, 35], manifest = Config.NONE,
    shadows = [PrivatePreviewProtectionTest.PreviewActivityShadow::class,
        PrivatePreviewProtectionTest.VisualWebViewShadow::class])
class PrivatePreviewProtectionTest {
    @Implements(android.app.Activity::class)
    class PreviewActivityShadow : ShadowActivity() {
        var recentsEnabled = true
        var failRelease = false
        @Implementation(minSdk = 33)
        fun setRecentsScreenshotEnabled(enabled: Boolean) {
            check(!enabled || !failRelease) { "Preview policy update failed" }
            recentsEnabled = enabled
        }
    }

    @Implements(WebView::class)
    class VisualWebViewShadow : ShadowWebView() {
        var ready: WebView.VisualStateCallback? = null
        @Implementation
        fun postVisualStateCallback(id: Long, callback: WebView.VisualStateCallback) { ready = callback }
    }

    private val controllers = mutableListOf<org.robolectric.android.controller.ActivityController<AppCompatActivity>>()
    private val state = PrivatePreviewProtection.State()

    private fun host(): Pair<AppCompatActivity, WebView> {
        val controller = Robolectric.buildActivity(AppCompatActivity::class.java)
        controller.get().setTheme(androidx.appcompat.R.style.Theme_AppCompat)
        controller.setup().visible()
        controllers.add(controller)
        val activity = controller.get()
        val webView = WebView(activity)
        activity.setContentView(webView)
        return activity to webView
    }

    private fun secure(activity: AppCompatActivity) =
        activity.window.attributes.flags and WindowManager.LayoutParams.FLAG_SECURE != 0

    private fun protected(activity: AppCompatActivity) =
        if (android.os.Build.VERSION.SDK_INT >= 33)
            !(shadowOf(activity) as PreviewActivityShadow).recentsEnabled
        else secure(activity)

    private fun draw(webView: WebView) {
        (shadowOf(webView) as VisualWebViewShadow).ready!!.onComplete(1)
        webView.viewTreeObserver.dispatchOnDraw()
        shadowOf(android.os.Looper.getMainLooper()).idle()
    }

    @After
    fun cleanup() {
        controllers.forEach { it.pause().stop().destroy() }
    }

    // @spec CLIENT-146 CLIENT-147 CLIENT-149
    @Test
    fun protectsTheActivityAndWaitsForANormalFrameBeforeReleasing() {
        val (activity, webView) = host()
        val policy = PrivatePreviewProtection(activity, webView, state)
        policy.protect()
        assertTrue(protected(activity))
        if (android.os.Build.VERSION.SDK_INT >= 33) assertFalse(secure(activity))
        var finished = false
        policy.release({ finished = true }, { fail(it) })
        assertTrue(protected(activity))
        assertFalse(finished)
        draw(webView)
        assertTrue(finished)
        assertFalse(protected(activity))
    }

    // @spec CLIENT-148 CLIENT-149
    @Test
    fun retainsProtectionAcrossRecreationAndRejectsAnOlderExit() {
        val (oldActivity, oldView) = host()
        val old = PrivatePreviewProtection(oldActivity, oldView, state)
        old.protect()
        var rejected = false
        old.release({ fail("A stale exit released protection") }, { rejected = true })
        old.protect()
        draw(oldView)
        assertTrue(rejected)
        assertTrue(protected(oldActivity))
        old.destroy()
        val (activity, webView) = host()
        val recreated = PrivatePreviewProtection(activity, webView, state)
        assertTrue(protected(activity))
        controllers.last().pause().stop().start().resume()
        assertTrue(protected(activity))
        recreated.release({}, { fail(it) })
        draw(webView)
        assertFalse(protected(activity))
    }

    // @spec CLIENT-147 CLIENT-149
    @Test
    fun preservesAnExistingSecureWindowRestriction() {
        val (activity, webView) = host()
        activity.window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
        val policy = PrivatePreviewProtection(activity, webView, state)
        policy.protect()
        policy.release({}, { fail(it) })
        draw(webView)
        assertTrue(secure(activity))
    }

    // @spec CLIENT-149
    @Test
    fun aMissingFrameTimesOutWithoutUnprotecting() {
        val (activity, webView) = host()
        val policy = PrivatePreviewProtection(activity, webView, state)
        policy.protect()
        var error: String? = null
        policy.release({ fail("No normal frame was drawn") }, { error = it })
        shadowOf(android.os.Looper.getMainLooper()).idleFor(java.time.Duration.ofSeconds(9))
        assertNotNull(error)
        assertTrue(protected(activity))
        draw(webView)
        assertTrue(protected(activity))
    }

    // @spec CLIENT-148 CLIENT-149
    @Test
    fun anotherPluginInstanceOnTheSameWindowRetainsFlagOwnership() {
        val (activity, webView) = host()
        PrivatePreviewProtection(activity, webView, state).protect()
        val replacement = PrivatePreviewProtection(activity, webView, state)
        assertTrue(protected(activity))
        replacement.release({}, { fail(it) })
        draw(webView)
        assertFalse(protected(activity))
    }

    // @spec CLIENT-149
    @Test
    @Config(sdk = [33, 35])
    fun aNativeReleaseFailureRetainsProtectionForRetry() {
        val (activity, webView) = host()
        val shadow = shadowOf(activity) as PreviewActivityShadow
        val policy = PrivatePreviewProtection(activity, webView, state)
        policy.protect()
        shadow.failRelease = true
        var error: String? = null
        policy.release({ fail("A failed policy update was reported as successful") }, { error = it })
        draw(webView)
        assertNotNull(error)
        assertTrue(protected(activity))
        shadow.failRelease = false
        policy.release({}, { fail(it) })
        draw(webView)
        assertFalse(protected(activity))
    }
}
