package app.swick.digitalfortress.client

import android.app.Activity
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.view.ViewTreeObserver
import android.view.Window
import android.view.WindowManager
import android.webkit.WebView
import java.lang.ref.WeakReference
import java.util.WeakHashMap

// @spec CLIENT-146 CLIENT-147 CLIENT-148 CLIENT-149
internal class PrivatePreviewProtection(
    private val activity: Activity,
    private val catalog: WebView,
    private val state: State = retained,
) {
    internal class State {
        var enabled = false
        var generation = 0L
        var active: WeakReference<PrivatePreviewProtection>? = null
        val secureWindows = WeakHashMap<Window, Boolean>()
    }

    private val handler = Handler(Looper.getMainLooper())
    private var cancelRelease: (() -> Unit)? = null

    init {
        state.active = WeakReference(this)
        if (state.enabled) applyProtection()
    }

    fun protect() {
        applyProtection()
        state.enabled = true
        state.generation++
        cancelRelease?.invoke()
    }

    private fun applyProtection() {
        if (Build.VERSION.SDK_INT >= 33) {
            activity.setRecentsScreenshotEnabled(false)
        } else if (activity.window.attributes.flags and WindowManager.LayoutParams.FLAG_SECURE == 0) {
            activity.window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
            state.secureWindows[activity.window] = true
        }
    }

    fun release(resolve: () -> Unit, reject: (String) -> Unit) {
        cancelRelease?.invoke()
        if (!state.enabled) {
            resolve()
            return
        }
        val generation = state.generation
        var pending = true
        var drawListener: ViewTreeObserver.OnDrawListener? = null
        lateinit var timeout: Runnable
        fun finish(error: String?) {
            if (!pending) return
            pending = false
            handler.removeCallbacks(timeout)
            drawListener?.let { if (catalog.viewTreeObserver.isAlive) catalog.viewTreeObserver.removeOnDrawListener(it) }
            cancelRelease = null
            if (error == null) resolve() else reject(error)
        }
        fun current(): Boolean {
            if (!pending) return false
            if (state.generation != generation || state.active?.get() !== this ||
                activity.isDestroyed || activity.isFinishing) {
                finish("Android preview release was superseded. Protection remains active.")
                return false
            }
            return true
        }
        timeout = Runnable { finish("The normal Android frame was not drawn. Preview protection remains active.") }
        cancelRelease = { finish("Android preview release was superseded. Protection remains active.") }
        handler.postDelayed(timeout, 8_000)
        try {
            catalog.postVisualStateCallback(generation, object : WebView.VisualStateCallback() {
                override fun onComplete(requestId: Long) {
                    if (!current()) return
                    // The visual callback makes the DOM ready for the NEXT draw, not the previous snapshot.
                    drawListener = ViewTreeObserver.OnDrawListener {
                        catalog.post {
                            if (current()) {
                                try {
                                    if (Build.VERSION.SDK_INT >= 33) activity.setRecentsScreenshotEnabled(true)
                                    else if (state.secureWindows[activity.window] == true) {
                                        activity.window.clearFlags(WindowManager.LayoutParams.FLAG_SECURE)
                                        state.secureWindows.remove(activity.window)
                                    }
                                    state.enabled = false
                                    finish(null)
                                } catch (error: RuntimeException) {
                                    finish("Could not release Android preview protection: ${error.message}")
                                }
                            }
                        }
                    }
                    catalog.viewTreeObserver.addOnDrawListener(drawListener)
                    catalog.invalidate()
                }
            })
        } catch (error: RuntimeException) {
            finish("Could not prepare the normal Android frame: ${error.message}")
        }
    }

    fun destroy() {
        cancelRelease?.invoke()
        if (state.active?.get() === this) state.active = null
    }

    private companion object {
        val retained = State()
    }
}
