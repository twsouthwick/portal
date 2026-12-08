package app.swick.digitalfortress.client

import android.app.Activity
import android.content.Context
import android.content.res.ColorStateList
import android.animation.ValueAnimator
import android.content.res.Configuration
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.ColorFilter
import android.graphics.PixelFormat
import android.graphics.drawable.Drawable
import android.graphics.Paint
import android.graphics.Path
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.os.Build
import android.os.SystemClock
import android.text.TextUtils
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.view.ViewConfiguration
import android.view.ViewGroup
import android.view.animation.AccelerateDecelerateInterpolator
import android.webkit.WebView
import android.widget.Button
import android.widget.FrameLayout
import android.widget.ImageButton
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import androidx.activity.OnBackPressedCallback
import androidx.annotation.Keep
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import androidx.swiperefreshlayout.widget.SwipeRefreshLayout
import java.lang.ref.WeakReference
import java.net.URI
import java.util.WeakHashMap

// Trusted native chrome, outside the remote document and its WebView.
@Keep
object EmbeddedFrame {
    private val frames = WeakHashMap<WebView, WeakReference<SiteFrame>>()

    /** The frame attached around [webView], if it is still attached. */
    internal fun frameOf(webView: WebView): SiteFrame? = frames[webView]?.get()

    // @spec CLIENT-055 CLIENT-063 CLIENT-064 CLIENT-065 CLIENT-066 CLIENT-087 CLIENT-088 CLIENT-095 CLIENT-096 CLIENT-097 CLIENT-122 CLIENT-123 CLIENT-124 CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-129
    @JvmStatic
    fun attach(
        activity: Activity, webView: WebView, siteName: String,
        siteUrl: String = "", issuerOrigin: String = "",
        returnToDigitalFortress: () -> Unit = { activity.finish() },
        closeTab: () -> Unit = returnToDigitalFortress,
        closeAllTabs: (() -> Unit)? = null,
        overview: TabOverview = TabOverview(activity, returnToDigitalFortress, closeAllTabs),
        showTabs: (() -> Unit)? = null,
    ): SiteFrame {
        val host = activity as AppCompatActivity
        val parent = webView.parent as ViewGroup
        val index = parent.indexOfChild(webView)
        val originalParams = webView.layoutParams
        parent.removeView(webView)
        val frame = SiteFrame(activity, webView, siteName, siteUrl, issuerOrigin, overview, returnToDigitalFortress, closeTab, showTabs)
        frames[webView] = WeakReference(frame)
        parent.addView(frame, index, originalParams)
        frame.applyTheme()
        ViewCompat.setOnApplyWindowInsetsListener(frame) { view, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout())
            val keyboard = insets.getInsets(WindowInsetsCompat.Type.ime())
            view.setPadding(bars.left, bars.top, bars.right, maxOf(bars.bottom, keyboard.bottom))
            insets
        }
        ViewCompat.requestApplyInsets(frame)
        host.onBackPressedDispatcher.addCallback(host, frame.back)
        frame.updateTitle(webView.url.orEmpty(), null)
        return frame
    }

    // @spec CLIENT-126 CLIENT-134
    @JvmStatic
    fun isOverviewOpen(webView: WebView): Boolean = frameOf(webView)?.isOverviewOpen == true

    // @spec CLIENT-126 CLIENT-134
    @JvmStatic
    fun setOverview(webView: WebView, open: Boolean) {
        frameOf(webView)?.setOverview(open)
    }

    // @spec CLIENT-126 CLIENT-128
    @JvmStatic
    fun updateTabs(
        webView: WebView, tabs: List<TabInfo>, selectedId: String?,
        select: (String) -> Unit, close: (String) -> Unit,
    ) {
        val frame = frameOf(webView) ?: return
        frame.setTabCount(tabs.size)
        frame.overview.update(tabs, selectedId, select, close)
    }

    // @spec CLIENT-130 CLIENT-133
    @JvmStatic
    fun setTabWarning(webView: WebView, warning: String?) {
        frameOf(webView)?.setTabWarning(warning)
    }

    // @spec CLIENT-122
    @JvmStatic
    fun home(webView: WebView, siteUrl: String) {
        (frameOf(webView) ?: error("No embedded site is open.")).home(siteUrl)
    }

    // @spec CLIENT-123 CLIENT-124
    @JvmStatic
    fun refresh(webView: WebView) {
        (frameOf(webView) ?: error("No embedded site is open.")).refresh()
    }

    @JvmStatic
    fun isHomePending(webView: WebView): Boolean = frameOf(webView)?.isHomePending == true

    // @spec CLIENT-095 CLIENT-096
    @JvmStatic
    fun loadStarted(webView: WebView, url: String? = null) {
        frameOf(webView)?.loadStarted(url)
    }

    // @spec CLIENT-095 CLIENT-096
    @JvmStatic
    fun loadFinished(webView: WebView, url: String? = null): Boolean =
        frameOf(webView)?.loadFinished(url) ?: false

    // @spec CLIENT-087 CLIENT-088 CLIENT-097
    @JvmStatic
    fun updateTitle(webView: WebView, url: String?, title: String?) {
        frameOf(webView)?.updateTitle(url, title)
    }

    internal fun control(context: Context, action: () -> Unit) {
        try {
            action()
        } catch (error: Exception) {
            android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded tab control failed", error)
            Toast.makeText(context, error.message ?: "Could not control the website tabs. Please try again.", Toast.LENGTH_LONG).show()
        }
    }

    /** Native chrome around one embedded site: header, warning, progress, and the refreshable page. */
    class SiteFrame internal constructor(
        context: Context,
        val webView: WebView,
        siteName: String,
        val siteUrl: String,
        val issuerOrigin: String,
        /** The tab overview this frame shows in place of the page; viewers share one across frames. */
        val overview: TabOverview,
        private val returnToDigitalFortress: () -> Unit,
        closeTab: () -> Unit,
        /** When set, the tab switcher hands off to the catalog's tab overview instead of the native one. */
        private val showTabs: (() -> Unit)? = null,
    ) : LinearLayout(context) {
        private val density = resources.displayMetrics.density
        private val title = TextView(context).apply {
            tag = "embedded-title"
            text = siteName
            textSize = 16f
            setTypeface(typeface, android.graphics.Typeface.BOLD)
            setSingleLine()
            ellipsize = TextUtils.TruncateAt.END
        }
        private val divider = TextView(context).apply {
            tag = "embedded-divider"
            text = "·"
            textSize = 16f
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            val gap = (8 * density).toInt()
            setPadding(gap, 0, gap, 0)
            visibility = View.GONE
        }
        private val pageTitle = TextView(context).apply {
            tag = "embedded-page-title"
            textSize = 14f
            setSingleLine()
            ellipsize = TextUtils.TruncateAt.END
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            visibility = View.GONE
        }
        private val backButton = actionButton(null, "Back").apply {
            setImageResource(androidx.appcompat.R.drawable.abc_ic_ab_back_material)
        }
        private val tabSwitcher = if (overview.managesTabs) actionButton("embedded-tab-count", "Open tabs", "grid") else null
        private val homeButton = actionButton("embedded-home", "Home", "home")
        private val refreshButton = actionButton("embedded-refresh", "Refresh", "refresh")
        private val closeButton = actionButton("embedded-close", "Close", "close")
        private val warning = TextView(context).apply {
            tag = "embedded-tab-warning"
            textSize = 14f
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_ASSERTIVE
            val padding = (12 * density).toInt()
            setPadding(padding, (4 * density).toInt(), padding, (4 * density).toInt())
            visibility = View.GONE
        }
        // @spec CLIENT-096
        private val progress: ProgressBar = HeaderProgress(context).apply {
            tag = "embedded-progress"
            isIndeterminate = true
            contentDescription = "Loading page"
            visibility = View.INVISIBLE
        }
        private val spinner = ProgressBar(context).apply {
            tag = "embedded-spinner"
            isIndeterminate = true
            contentDescription = "Loading site"
        }
        private val pullRefresh: SwipeRefreshLayout = PullRefresh(context)

        /** Enabled while this frame's tab is selected, so system Back follows the frame's Back. */
        val back = object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() { navigate() }
        }

        private var currentUrl = ""
        private var rawTitle: String? = null
        private var titlePending = false
        private var resetHistoryOnFinish = false
        private var homeNavigationUrl: String? = null
        private var activeLoadUrl: String? = null
        private var loading = true

        val isOverviewOpen: Boolean
            get() = overview.parent === this && overview.visibility == View.VISIBLE

        val isHomePending: Boolean
            get() = resetHistoryOnFinish

        init {
            orientation = VERTICAL
            val size = (44 * density).toInt()
            val padding = (8 * density).toInt()
            addView(LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                setPadding(padding, (4 * density).toInt(), (12 * density).toInt(), (4 * density).toInt())
                addView(backButton, LinearLayout.LayoutParams(size, size).apply { marginEnd = padding })
                addView(LocationRow(context, title, divider, pageTitle), LinearLayout.LayoutParams(
                    0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f,
                ))
                listOfNotNull(tabSwitcher, homeButton, refreshButton, closeButton).forEach {
                    addView(it, LinearLayout.LayoutParams(size, size))
                }
            })
            addView(warning, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
            addView(progress, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, (3 * density).toInt().coerceAtLeast(1)))
            val content = FrameLayout(context).apply { tag = "embedded-content" }
            content.addView(webView, ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
            // @spec CLIENT-095
            webView.visibility = View.INVISIBLE
            content.addView(spinner, FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.CENTER,
            ))
            pullRefresh.tag = "embedded-pull-refresh"
            pullRefresh.addView(content, ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
            pullRefresh.setOnChildScrollUpCallback { _, _ -> loading || webView.canScrollVertically(-1) }
            pullRefresh.setOnRefreshListener {
                if (visibility != View.VISIBLE || loading || webView.canScrollVertically(-1)) pullRefresh.isRefreshing = false
                else reload()
            }
            addView(pullRefresh, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))
            if (overview.parent == null) addView(overview, overviewParams())

            backButton.setOnClickListener { navigate() }
            // @spec CLIENT-145
            tabSwitcher?.setOnClickListener { showTabs?.invoke() ?: setOverview(true) }
            homeButton.setOnClickListener {
                try {
                    home(siteUrl)
                } catch (error: Exception) {
                    android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded home navigation failed", error)
                    Toast.makeText(context, "Could not return to the site's home page. Please try again.", Toast.LENGTH_LONG).show()
                }
            }
            refreshButton.setOnClickListener { reload() }
            closeButton.setOnClickListener { control(context, closeTab) }
        }

        private fun actionButton(tag: String?, description: String, icon: String? = null) = ImageButton(context).apply {
            this.tag = tag
            contentDescription = description
            if (icon != null) setImageDrawable(FrameActionIcon(icon))
            minimumWidth = (44 * density).toInt()
            minimumHeight = (44 * density).toInt()
        }

        private fun overviewParams() = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f)

        private fun navigate() {
            try {
                if (isOverviewOpen) setOverview(false)
                else if (resetHistoryOnFinish) returnToDigitalFortress()
                else if (webView.canGoBack()) webView.goBack()
                else returnToDigitalFortress()
            } catch (error: Exception) {
                android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded navigation failed", error)
                Toast.makeText(context, "Could not return to Digital Fortress. Please try again.", Toast.LENGTH_LONG).show()
            }
        }

        private fun reload() {
            try {
                refresh()
            } catch (error: Exception) {
                pullRefresh.isRefreshing = false
                android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded refresh failed", error)
                Toast.makeText(context, "Could not refresh the page. Please try again.", Toast.LENGTH_LONG).show()
            }
        }

        /** Moves the shared overview, closed, into this frame below the page. */
        fun hostOverview() {
            if (overview.parent === this) return
            (overview.parent as? ViewGroup)?.removeView(overview)
            overview.visibility = View.GONE
            addView(overview, indexOfChild(pullRefresh) + 1, overviewParams())
            applyTheme()
        }

        // @spec CLIENT-126 CLIENT-134
        fun setOverview(open: Boolean) {
            val wasOpen = isOverviewOpen
            if (open) {
                hostOverview()
                overview.visibility = View.VISIBLE
            } else if (overview.parent === this) {
                overview.visibility = View.GONE
            }
            pullRefresh.visibility = if (open) View.GONE else View.VISIBLE
            tabSwitcher?.let {
                it.isSelected = open
                if (wasOpen && !open) it.requestFocus()
            }
            if (open) overview.focusFirst()
        }

        fun setTabCount(count: Int) {
            tabSwitcher?.contentDescription = "Open tabs ($count)"
        }

        // @spec CLIENT-130 CLIENT-133
        fun setTabWarning(text: String?) {
            warning.text = text.orEmpty()
            warning.visibility = if (text.isNullOrBlank()) View.GONE else View.VISIBLE
        }

        // @spec CLIENT-122
        fun home(siteUrl: String) {
            require(siteUrl == this.siteUrl) { "The home URL does not match the embedded site." }
            try {
                webView.stopLoading()
                resetHistoryOnFinish = true
                homeNavigationUrl = null
                webView.clearHistory()
                webView.loadUrl(siteUrl)
            } catch (error: Exception) {
                resetHistoryOnFinish = false
                homeNavigationUrl = null
                throw error
            }
        }

        // @spec CLIENT-123 CLIENT-124
        fun refresh() {
            val wasLoading = loading
            val wasTitlePending = titlePending
            val previousLoadUrl = activeLoadUrl
            try {
                loadStarted()
                webView.reload()
            } catch (error: Exception) {
                loading = wasLoading
                titlePending = wasTitlePending
                activeLoadUrl = previousLoadUrl
                if (!wasLoading) progress.visibility = View.INVISIBLE
                throw error
            }
        }

        // @spec CLIENT-095 CLIENT-096
        fun loadStarted(url: String? = null) {
            loading = true
            activeLoadUrl = url
            if (resetHistoryOnFinish && url != null) homeNavigationUrl = url
            titlePending = true
            if (webView.visibility == View.VISIBLE) progress.visibility = View.VISIBLE
        }

        // @spec CLIENT-095 CLIENT-096
        fun loadFinished(url: String? = null): Boolean {
            if (url != null && activeLoadUrl != null && url != activeLoadUrl) return false
            loading = false
            pullRefresh.isRefreshing = false
            if (resetHistoryOnFinish && url != null && url == homeNavigationUrl && url == webView.url) {
                webView.clearHistory()
                resetHistoryOnFinish = false
                homeNavigationUrl = null
            }
            if (titlePending) rawTitle = null
            titlePending = false
            spinner.visibility = View.GONE
            progress.visibility = View.INVISIBLE
            webView.visibility = View.VISIBLE
            return true
        }

        /**
         * Shows the page title for the main-frame [url] (null keeps the last known URL). A non-null
         * [title] replaces the remembered document title; null keeps it (for example after a
         * same-document location change).
         */
        // @spec CLIENT-087 CLIENT-088 CLIENT-097
        fun updateTitle(url: String?, title: String?) {
            if (url != null) currentUrl = url
            if (title != null) {
                rawTitle = title
                titlePending = false
            }
            val shown = frameTitle(currentUrl, rawTitle, siteUrl, issuerOrigin)
            val visibility = if (shown == null) View.GONE else View.VISIBLE
            pageTitle.text = shown.orEmpty()
            pageTitle.visibility = visibility
            divider.visibility = visibility
        }

        fun applyTheme() {
            val palette = Palette(context)
            setBackgroundColor(palette.background)
            pullRefresh.setColorSchemeColors(palette.focus)
            pullRefresh.setProgressBackgroundColorSchemeColor(palette.refreshBackground)
            styleControls(this, palette, title)
        }

        override fun onConfigurationChanged(newConfig: Configuration) {
            super.onConfigurationChanged(newConfig)
            applyTheme()
        }

        /** Removes this frame and its Back handling; the shared overview is left free for another frame. */
        fun detach() {
            back.remove()
            frames.remove(webView)
            if (overview.parent === this) removeView(overview)
            (parent as? ViewGroup)?.removeView(this)
        }
    }

    internal class Palette(context: Context) {
        private val dark = context.resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK ==
            Configuration.UI_MODE_NIGHT_YES
        val density = context.resources.displayMetrics.density
        val background = Color.parseColor(if (dark) "#292929" else "#ffffff")
        val foreground = Color.parseColor(if (dark) "#ffffff" else "#242424")
        val buttonFill = Color.parseColor(if (dark) "#1f1f1f" else "#f0f0f0")
        val border = Color.parseColor(if (dark) "#adadad" else "#616161")
        val focus = Color.parseColor(if (dark) "#96c6fa" else "#0f6cbd")
        val muted = Color.parseColor(if (dark) "#d6d6d6" else "#616161")
        val ripple = Color.parseColor(if (dark) "#5a5a5a" else "#d1d1d1")
        val refreshBackground = if (dark) Color.parseColor("#1f1f1f") else Color.WHITE
    }

    /** Styles the text, progress, and button descendants of [root]; [emphasized] text uses the foreground color. */
    internal fun styleControls(root: ViewGroup, palette: Palette, emphasized: TextView? = null) {
        val density = palette.density
        for (i in 0 until root.childCount) {
            val child = root.getChildAt(i)
            if (child is TextView) child.setTextColor(if (child === emphasized) palette.foreground else palette.muted)
            if (child is ProgressBar) child.indeterminateTintList = ColorStateList.valueOf(palette.focus)
            // @spec CLIENT-097 — no fill or border at rest; press ripple and focus ring only.
            if (child is ImageButton) {
                val ring = GradientDrawable().apply {
                    shape = GradientDrawable.OVAL
                    setColor(Color.TRANSPARENT)
                    setStroke((2 * density).toInt().coerceAtLeast(1), ColorStateList(
                        arrayOf(intArrayOf(android.R.attr.state_focused), intArrayOf()),
                        intArrayOf(palette.focus, Color.TRANSPARENT),
                    ))
                }
                val mask = GradientDrawable().apply {
                    shape = GradientDrawable.OVAL
                    setColor(Color.WHITE)
                }
                child.background = RippleDrawable(ColorStateList.valueOf(palette.ripple), ring, mask)
                child.backgroundTintList = null
                child.imageTintList = ColorStateList.valueOf(palette.foreground)
            }
            if (child is Button) {
                val padding = intArrayOf(child.paddingLeft, child.paddingTop, child.paddingRight, child.paddingBottom)
                val shape = GradientDrawable().apply {
                    setColor(palette.buttonFill)
                    cornerRadius = 4 * density
                    setStroke((2 * density).toInt().coerceAtLeast(1), ColorStateList(
                        arrayOf(intArrayOf(android.R.attr.state_focused), intArrayOf()),
                        intArrayOf(palette.focus, palette.border),
                    ))
                }
                child.background = RippleDrawable(ColorStateList.valueOf(palette.ripple), shape, null)
                child.backgroundTintList = null
                child.setPadding(padding[0], padding[1], padding[2], padding[3])
            }
            if (child is ViewGroup && child !is WebView) styleControls(child, palette, emphasized)
        }
    }

    private const val MAX_TITLE_CODE_POINTS = 80

    private fun frameTitle(url: String, raw: String?, siteUrl: String, issuerOrigin: String): String? {
        val current = origin(url) ?: return null
        val site = origin(siteUrl) ?: return null
        if (current == origin(issuerOrigin) && current != site) return "Sign in"
        if (current != site) return null
        val title = raw.orEmpty()
            .split(Regex("[\\s\\p{Cc}]+"))
            .filter { it.isNotEmpty() }
            .joinToString(" ")
        val withoutScheme = url.substringAfter("://", "")
        if (title.isEmpty() || title == url || title == withoutScheme) return null
        val points = title.codePoints().toArray()
        if (points.size <= MAX_TITLE_CODE_POINTS) return title
        return String(points, 0, MAX_TITLE_CODE_POINTS - 1) + "…"
    }

    private fun origin(value: String): String? {
        val uri = try { URI(value) } catch (_: Exception) { return null }
        val scheme = uri.scheme?.lowercase() ?: return null
        val host = uri.host?.lowercase() ?: return null
        if (uri.rawUserInfo != null || (scheme != "https" && scheme != "http")) return null
        val port = if (uri.port == -1) (if (scheme == "https") 443 else 80) else uri.port
        if (port !in 0..65535) return null
        return "$scheme://$host:$port"
    }

    internal class FrameActionIcon(private val action: String) : Drawable() {
        private var tint: ColorStateList? = null
        private val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            style = Paint.Style.STROKE
            strokeWidth = 1.8f
            strokeCap = Paint.Cap.ROUND
            strokeJoin = Paint.Join.ROUND
        }
        private val path = Path()

        override fun draw(canvas: Canvas) {
            val scale = minOf(bounds.width(), bounds.height()) / 20f
            if (scale <= 0f) return
            val save = canvas.save()
            canvas.translate(
                bounds.left + (bounds.width() - 20f * scale) / 2f,
                bounds.top + (bounds.height() - 20f * scale) / 2f,
            )
            canvas.scale(scale, scale)
            path.reset()
            if (action == "home") {
                path.moveTo(2.5f, 9f)
                path.lineTo(10f, 3f)
                path.lineTo(17.5f, 9f)
                path.moveTo(4.5f, 7.5f)
                path.lineTo(4.5f, 17f)
                path.lineTo(8.5f, 17f)
                path.lineTo(8.5f, 12f)
                path.lineTo(11.5f, 12f)
                path.lineTo(11.5f, 17f)
                path.lineTo(15.5f, 17f)
                path.lineTo(15.5f, 7.5f)
            } else if (action == "refresh") {
                path.addArc(3f, 3f, 17f, 17f, 10f, 320f)
                path.moveTo(16.5f, 3f)
                path.lineTo(16.5f, 8f)
                path.lineTo(11.5f, 8f)
            } else if (action == "close") {
                path.moveTo(5f, 5f)
                path.lineTo(15f, 15f)
                path.moveTo(15f, 5f)
                path.lineTo(5f, 15f)
            } else {
                path.addRect(3f, 3f, 8f, 8f, Path.Direction.CW)
                path.addRect(12f, 3f, 17f, 8f, Path.Direction.CW)
                path.addRect(3f, 12f, 8f, 17f, Path.Direction.CW)
                path.addRect(12f, 12f, 17f, 17f, Path.Direction.CW)
            }
            canvas.drawPath(path, paint)
            canvas.restoreToCount(save)
        }

        override fun setAlpha(alpha: Int) {
            paint.alpha = alpha
            invalidateSelf()
        }

        override fun setColorFilter(colorFilter: ColorFilter?) {
            paint.colorFilter = colorFilter
            invalidateSelf()
        }

        override fun setTintList(tint: ColorStateList?) {
            this.tint = tint
            onStateChange(state)
        }

        override fun onStateChange(state: IntArray): Boolean {
            val color = tint?.getColorForState(state, tint!!.defaultColor) ?: Color.BLACK
            if (paint.color == color) return false
            paint.color = color
            invalidateSelf()
            return true
        }

        override fun isStateful(): Boolean = tint?.isStateful == true || super.isStateful()

        @Deprecated("Deprecated in Java")
        override fun getOpacity(): Int = PixelFormat.TRANSLUCENT
    }

    // @spec CLIENT-124
    private class PullRefresh(context: Context) : SwipeRefreshLayout(context) {
        private val slop = ViewConfiguration.get(context).scaledTouchSlop
        private var startX = 0f
        private var startY = 0f
        private var horizontal = false

        private fun isHorizontal(event: MotionEvent): Boolean {
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    startX = event.x
                    startY = event.y
                    horizontal = false
                }
                MotionEvent.ACTION_MOVE -> {
                    val dx = kotlin.math.abs(event.x - startX)
                    val dy = kotlin.math.abs(event.y - startY)
                    if (dx > slop && dx >= dy) horizontal = true
                }
            }
            return horizontal
        }

        override fun onInterceptTouchEvent(event: MotionEvent): Boolean =
            !isHorizontal(event) && super.onInterceptTouchEvent(event)

        override fun onTouchEvent(event: MotionEvent): Boolean =
            !isHorizontal(event) && super.onTouchEvent(event)
    }

    /**
     * Lays out the site name, divider, and page title in one row. The site name keeps its natural
     * width unless it alone overflows; the page title takes what remains and truncates first.
     */
    // @spec CLIENT-097
    private class LocationRow(
        context: Context,
        private val name: TextView,
        private val divider: TextView,
        private val pageTitle: TextView,
    ) : ViewGroup(context) {
        init {
            addView(name)
            addView(divider)
            addView(pageTitle)
        }

        override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
            val available = MeasureSpec.getSize(widthMeasureSpec)
            val unbounded = MeasureSpec.makeMeasureSpec(0, MeasureSpec.UNSPECIFIED)
            name.measure(
                MeasureSpec.makeMeasureSpec(available, MeasureSpec.AT_MOST),
                unbounded,
            )
            var used = name.measuredWidth
            if (divider.visibility != View.GONE) {
                divider.measure(
                    MeasureSpec.makeMeasureSpec((available - used).coerceAtLeast(0), MeasureSpec.AT_MOST),
                    unbounded,
                )
                used += divider.measuredWidth
            }
            if (pageTitle.visibility != View.GONE) {
                pageTitle.measure(MeasureSpec.makeMeasureSpec((available - used).coerceAtLeast(0), MeasureSpec.AT_MOST), unbounded)
                used += pageTitle.measuredWidth
            }
            val height = listOf(name, divider, pageTitle)
                .filter { it.visibility != View.GONE }
                .maxOf { it.measuredHeight }
            setMeasuredDimension(
                resolveSize(used, widthMeasureSpec),
                resolveSize(height, heightMeasureSpec),
            )
        }

        override fun onLayout(changed: Boolean, l: Int, t: Int, r: Int, b: Int) {
            val rtl = layoutDirection == View.LAYOUT_DIRECTION_RTL
            var offset = 0
            for (child in listOf(name, divider, pageTitle)) {
                if (child.visibility == View.GONE) continue
                val top = (height - child.measuredHeight) / 2
                val left = if (rtl) width - offset - child.measuredWidth else offset
                child.layout(left, top, left + child.measuredWidth, top + child.measuredHeight)
                offset += child.measuredWidth
            }
        }
    }

    /** A solid bar that slides across the header while a later page loads, matching desktop. */
    // @spec CLIENT-096
    private class HeaderProgress(context: Context) : ProgressBar(context, null, android.R.attr.progressBarStyleHorizontal) {
        private val paint = Paint(Paint.ANTI_ALIAS_FLAG)
        private var startedAt = SystemClock.uptimeMillis()

        init {
            indeterminateDrawable = null
            progressDrawable = null
        }

        override fun onVisibilityAggregated(isVisible: Boolean) {
            super.onVisibilityAggregated(isVisible)
            if (isVisible) {
                startedAt = SystemClock.uptimeMillis()
                postInvalidateOnAnimation()
            }
        }

        override fun onDraw(canvas: Canvas) {
            paint.color = indeterminateTintList?.defaultColor ?: Color.parseColor("#0f6cbd")
            val w = width.toFloat()
            val bar = w * 0.4f
            val animate = Build.VERSION.SDK_INT < Build.VERSION_CODES.O || ValueAnimator.areAnimatorsEnabled()
            val left = if (animate) {
                val elapsed = (SystemClock.uptimeMillis() - startedAt) % CYCLE_MS
                val fraction = EASE.getInterpolation(elapsed / CYCLE_MS.toFloat())
                -bar + fraction * (w + bar)
            } else {
                (w - bar) / 2
            }
            canvas.drawRect(left, 0f, left + bar, height.toFloat(), paint)
            if (animate && isShown) postInvalidateOnAnimation()
        }

        private companion object {
            const val CYCLE_MS = 1200L
            val EASE = AccelerateDecelerateInterpolator()
        }
    }
}
