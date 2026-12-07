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
import android.widget.ScrollView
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
import java.net.URI

// Trusted native chrome, outside the remote document and its WebView.
@Keep
object EmbeddedFrame {
    // @spec CLIENT-055 CLIENT-063 CLIENT-064 CLIENT-065 CLIENT-066 CLIENT-087 CLIENT-088 CLIENT-095 CLIENT-096 CLIENT-097 CLIENT-122 CLIENT-123 CLIENT-124 CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-129
    @JvmStatic
    fun attach(
        activity: Activity, webView: WebView, siteName: String,
        siteUrl: String = "", issuerOrigin: String = "",
        returnToDigitalFortress: () -> Unit = { activity.finish() },
        closeTab: () -> Unit = returnToDigitalFortress,
        closeAllTabs: (() -> Unit)? = null,
    ): OnBackPressedCallback {
        val host = activity as AppCompatActivity
        val parent = webView.parent as ViewGroup
        val index = parent.indexOfChild(webView)
        val originalParams = webView.layoutParams
        val frame = DigitalFortressFrame(activity, siteUrl, issuerOrigin)
        val density = activity.resources.displayMetrics.density
        val title = TextView(activity).apply {
            tag = "embedded-title"
            text = siteName
            textSize = 16f
            setTypeface(typeface, android.graphics.Typeface.BOLD)
            setSingleLine()
            ellipsize = TextUtils.TruncateAt.END
        }
        val divider = TextView(activity).apply {
            tag = "embedded-divider"
            text = "·"
            textSize = 16f
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            val gap = (8 * density).toInt()
            setPadding(gap, 0, gap, 0)
            visibility = View.GONE
        }
        val pageTitle = TextView(activity).apply {
            tag = "embedded-page-title"
            textSize = 14f
            setSingleLine()
            ellipsize = TextUtils.TruncateAt.END
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            visibility = View.GONE
        }
        val back = ImageButton(activity).apply {
            contentDescription = "Back"
            setImageResource(androidx.appcompat.R.drawable.abc_ic_ab_back_material)
            val size = (44 * density).toInt()
            minimumWidth = size
            minimumHeight = size
        }
        val homeButton = ImageButton(activity).apply {
            tag = "embedded-home"
            contentDescription = "Home"
            setImageDrawable(FrameActionIcon("home"))
            val size = (44 * density).toInt()
            minimumWidth = size
            minimumHeight = size
        }
        val refreshButton = ImageButton(activity).apply {
            tag = "embedded-refresh"
            contentDescription = "Refresh"
            setImageDrawable(FrameActionIcon("refresh"))
            val size = (44 * density).toInt()
            minimumWidth = size
            minimumHeight = size
        }
        val closeButton = ImageButton(activity).apply {
            tag = "embedded-close"
            contentDescription = "Close"
            setImageDrawable(FrameActionIcon("close"))
            val size = (44 * density).toInt()
            minimumWidth = size
            minimumHeight = size
        }
        val header = LinearLayout(activity).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            val padding = (8 * density).toInt()
            setPadding(padding, (4 * density).toInt(), (12 * density).toInt(), (4 * density).toInt())
            addView(back, LinearLayout.LayoutParams((44 * density).toInt(), (44 * density).toInt()).apply {
                marginEnd = padding
            })
            addView(LocationRow(activity, title, divider, pageTitle), LinearLayout.LayoutParams(
                0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f,
            ))
            if (closeAllTabs != null) addView(ImageButton(activity).apply {
                tag = "embedded-tab-count"
                contentDescription = "Open tabs"
                setImageDrawable(FrameActionIcon("grid"))
                minimumWidth = (44 * density).toInt()
                minimumHeight = (44 * density).toInt()
                setOnClickListener { setOverview(webView, true) }
            }, LinearLayout.LayoutParams((44 * density).toInt(), (44 * density).toInt()))
            addView(homeButton, LinearLayout.LayoutParams((44 * density).toInt(), (44 * density).toInt()))
            addView(refreshButton, LinearLayout.LayoutParams((44 * density).toInt(), (44 * density).toInt()))
            addView(closeButton, LinearLayout.LayoutParams((44 * density).toInt(), (44 * density).toInt()))
        }
        frame.addView(header)
        frame.addView(TextView(activity).apply {
            tag = "embedded-tab-warning"
            textSize = 14f
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_ASSERTIVE
            val padding = (12 * density).toInt()
            setPadding(padding, (4 * density).toInt(), padding, (4 * density).toInt())
            visibility = View.GONE
        }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        val overview = ScrollView(activity).apply {
            tag = "embedded-tabs"
            isFillViewport = true
            visibility = View.GONE
            addView(LinearLayout(activity).apply {
                orientation = LinearLayout.VERTICAL
                val padding = (12 * density).toInt()
                setPadding(padding, padding, padding, padding)
                addView(LinearLayout(activity).apply {
                    tag = "embedded-tab-list"
                    orientation = LinearLayout.VERTICAL
                })
                // @spec CLIENT-126 CLIENT-127 CLIENT-129
                if (closeAllTabs != null) addView(LinearLayout(activity).apply {
                orientation = LinearLayout.HORIZONTAL
                addView(Button(activity).apply {
                    tag = "embedded-catalog"
                    text = "Catalog"
                    setOnClickListener { control(activity, returnToDigitalFortress) }
                }, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
                addView(Button(activity).apply {
                    tag = "embedded-close-all"
                    text = "Close all"
                    setOnClickListener { control(activity, closeAllTabs) }
                }, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
                })
            })
        }
        // @spec CLIENT-096
        val progress = HeaderProgress(activity).apply {
            tag = "embedded-progress"
            isIndeterminate = true
            contentDescription = "Loading page"
            visibility = View.INVISIBLE
        }
        frame.addView(progress, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, (3 * density).toInt().coerceAtLeast(1)))
        parent.removeView(webView)
        val content = FrameLayout(activity).apply { tag = "embedded-content" }
        content.addView(webView, ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        // @spec CLIENT-095
        webView.visibility = View.INVISIBLE
        val spinner = ProgressBar(activity).apply {
            tag = "embedded-spinner"
            isIndeterminate = true
            contentDescription = "Loading site"
        }
        content.addView(spinner, FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.CENTER,
        ))
        fun reload() {
            try {
                refresh(webView)
            } catch (error: Exception) {
                frame.pullRefresh.isRefreshing = false
                android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded refresh failed", error)
                Toast.makeText(activity, "Could not refresh the page. Please try again.", Toast.LENGTH_LONG).show()
            }
        }
        frame.pullRefresh.apply {
            tag = "embedded-pull-refresh"
            addView(content, ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
            setOnChildScrollUpCallback { _, _ -> frame.loading || webView.canScrollVertically(-1) }
            setOnRefreshListener {
                if (frame.visibility != View.VISIBLE || frame.loading || webView.canScrollVertically(-1)) isRefreshing = false
                else reload()
            }
        }
        refreshButton.setOnClickListener { reload() }
        frame.addView(frame.pullRefresh, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))
        frame.addView(overview, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))
        parent.addView(frame, index, originalParams)
        frame.applyTheme()
        ViewCompat.setOnApplyWindowInsetsListener(frame) { view, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout())
            val keyboard = insets.getInsets(WindowInsetsCompat.Type.ime())
            view.setPadding(bars.left, bars.top, bars.right, maxOf(bars.bottom, keyboard.bottom))
            insets
        }
        ViewCompat.requestApplyInsets(frame)

        fun navigate() {
            try {
                if (isOverviewOpen(webView)) setOverview(webView, false)
                else if (frame.resetHistoryOnFinish) returnToDigitalFortress()
                else if (webView.canGoBack()) webView.goBack()
                else returnToDigitalFortress()
            } catch (error: Exception) {
                android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded navigation failed", error)
                Toast.makeText(activity, "Could not return to Digital Fortress. Please try again.", Toast.LENGTH_LONG).show()
            }

        }
        homeButton.setOnClickListener {
            try {
                home(webView, siteUrl)
            } catch (error: Exception) {
                android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded home navigation failed", error)
                Toast.makeText(activity, "Could not return to the site's home page. Please try again.", Toast.LENGTH_LONG).show()
            }
        }
        closeButton.setOnClickListener { control(activity, closeTab) }
        back.setOnClickListener { navigate() }
        val callback = object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() { navigate() }
        }
        host.onBackPressedDispatcher.addCallback(host, callback)
        updateTitle(webView, webView.url.orEmpty(), null)
        return callback
    }

    // @spec CLIENT-126 CLIENT-134
    @JvmStatic
    fun isOverviewOpen(webView: WebView): Boolean =
        (webView.parent?.parent?.parent as? DigitalFortressFrame)
            ?.findViewWithTag<View>("embedded-tabs")?.visibility == View.VISIBLE

    // @spec CLIENT-126 CLIENT-134
    @JvmStatic
    fun setOverview(webView: WebView, open: Boolean) {
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame ?: return
        val overview = frame.findViewWithTag<View>("embedded-tabs")
        val wasOpen = overview.visibility == View.VISIBLE
        overview.visibility = if (open) View.VISIBLE else View.GONE
        frame.pullRefresh.visibility = if (open) View.GONE else View.VISIBLE
        frame.findViewWithTag<ImageButton>("embedded-tab-count")?.let {
            it.isSelected = open
            if (wasOpen && !open) it.requestFocus()
        }
        if (open) frame.findViewWithTag<LinearLayout>("embedded-tab-list")
            ?.let { list -> if (list.childCount > 0) (list.getChildAt(0) as ViewGroup).getChildAt(0).requestFocus() }
    }

    private fun control(activity: Activity, action: () -> Unit) {
        try {
            action()
        } catch (error: Exception) {
            android.util.Log.e("DigitalFortressEmbeddedFrame", "Embedded tab control failed", error)
            Toast.makeText(activity, error.message ?: "Could not control the website tabs. Please try again.", Toast.LENGTH_LONG).show()
        }
    }

    // @spec CLIENT-126 CLIENT-128
    @JvmStatic
    fun updateTabs(
        webView: WebView, tabs: List<TabInfo>, selectedId: String?,
        select: (String) -> Unit, close: (String) -> Unit,
    ) {
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame ?: return
        val row = frame.findViewWithTag<LinearLayout>("embedded-tab-list")
        val focusedTag = row.findFocus()?.tag as? String
        val previousIds = (0 until row.childCount).mapNotNull { index ->
            ((row.getChildAt(index) as? ViewGroup)?.getChildAt(0)?.tag as? String)?.removePrefix("embedded-tab:")
        }
        row.removeAllViews()
        frame.findViewWithTag<ImageButton>("embedded-tab-count")?.apply {
            contentDescription = "Open tabs (${tabs.size})"
        }
        val density = frame.resources.displayMetrics.density
        tabs.forEach { tab ->
            val group = LinearLayout(frame.context).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
            }
            val selected = tab.id == selectedId
            val label = Button(frame.context).apply {
                tag = "embedded-tab:${tab.id}"
                text = tab.siteName
                contentDescription = "Select ${tab.siteName}"
                isSelected = selected
                ViewCompat.setStateDescription(this, if (selected) "Selected" else "Not selected")
                setTypeface(typeface, if (selected) android.graphics.Typeface.BOLD else android.graphics.Typeface.NORMAL)
                setOnClickListener { control(frame.context as Activity) { select(tab.id) } }
            }
            group.addView(label, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
            group.addView(ImageButton(frame.context).apply {
                tag = "embedded-tab-close:${tab.id}"
                contentDescription = "Close ${tab.siteName}"
                setImageDrawable(FrameActionIcon("close"))
                minimumWidth = (44 * density).toInt()
                minimumHeight = (44 * density).toInt()
                setOnClickListener { control(frame.context as Activity) { close(tab.id) } }
            })
            row.addView(group)
        }
        frame.applyTheme()
        restoreTabControlFocus(webView, focusedTag, previousIds)
    }

    @JvmStatic
    fun focusedTabControl(webView: WebView): String? {
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame ?: return null
        return frame.findViewWithTag<ScrollView>("embedded-tabs").findFocus()?.tag as? String
    }

    // @spec CLIENT-126 CLIENT-128
    @JvmStatic
    fun restoreTabControlFocus(webView: WebView, tag: String?, previousIds: List<String>) {
        if (tag == null) return
        val prefix = when {
            tag.startsWith("embedded-tab-close:") -> "embedded-tab-close:"
            tag.startsWith("embedded-tab:") -> "embedded-tab:"
            else -> return
        }
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame ?: return
        val strip = frame.findViewWithTag<ScrollView>("embedded-tabs")
        val index = previousIds.indexOf(tag.removePrefix(prefix))
        val candidates = listOf(tag) + if (index >= 0) {
            (previousIds.drop(index + 1) + previousIds.take(index).asReversed()).map { "$prefix$it" }
        } else emptyList()
        candidates.firstNotNullOfOrNull { strip.findViewWithTag<View>(it) }?.requestFocus()
    }

    // @spec CLIENT-130 CLIENT-133
    @JvmStatic
    fun setTabWarning(webView: WebView, warning: String?) {
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame ?: return
        val banner = frame.findViewWithTag<TextView>("embedded-tab-warning")
        banner.text = warning.orEmpty()
        banner.visibility = if (warning.isNullOrBlank()) View.GONE else View.VISIBLE
    }

    // @spec CLIENT-122
    @JvmStatic
    fun home(webView: WebView, siteUrl: String) {
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame
            ?: error("No embedded site is open.")
        require(siteUrl == frame.siteUrl) { "The home URL does not match the embedded site." }
        try {
            webView.stopLoading()
            frame.resetHistoryOnFinish = true
            frame.homeNavigationUrl = null
            webView.clearHistory()
            webView.loadUrl(siteUrl)
        } catch (error: Exception) {
            frame.resetHistoryOnFinish = false
            frame.homeNavigationUrl = null
            throw error
        }
    }

    // @spec CLIENT-123 CLIENT-124
    @JvmStatic
    fun refresh(webView: WebView) {
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame
            ?: error("No embedded site is open.")
        val wasLoading = frame.loading
        val wasTitlePending = frame.titlePending
        val previousLoadUrl = frame.activeLoadUrl
        try {
            loadStarted(webView)
            webView.reload()
        } catch (error: Exception) {
            frame.loading = wasLoading
            frame.titlePending = wasTitlePending
            frame.activeLoadUrl = previousLoadUrl
            if (!wasLoading) frame.findViewWithTag<ProgressBar>("embedded-progress")?.visibility = View.INVISIBLE
            throw error
        }
    }

    @JvmStatic
    fun isHomePending(webView: WebView): Boolean =
        (webView.parent?.parent?.parent as? DigitalFortressFrame)?.resetHistoryOnFinish == true

    // @spec CLIENT-095 CLIENT-096
    @JvmStatic
    fun loadStarted(webView: WebView, url: String? = null) {
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame ?: return
        frame.loading = true
        frame.activeLoadUrl = url
        if (frame.resetHistoryOnFinish && url != null) {
            frame.homeNavigationUrl = url
        }
        frame.titlePending = true
        if (webView.visibility == View.VISIBLE) {
            frame.findViewWithTag<ProgressBar>("embedded-progress")?.visibility = View.VISIBLE
        }
    }

    // @spec CLIENT-095 CLIENT-096
    @JvmStatic
    fun loadFinished(webView: WebView, url: String? = null): Boolean {
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame ?: return false
        if (url != null && frame.activeLoadUrl != null && url != frame.activeLoadUrl) return false
        frame.loading = false
        frame.pullRefresh.isRefreshing = false
        if (frame.resetHistoryOnFinish && url != null &&
            url == frame.homeNavigationUrl && url == webView.url
        ) {
            webView.clearHistory()
            frame.resetHistoryOnFinish = false
            frame.homeNavigationUrl = null
        }
        if (frame.titlePending) frame.rawTitle = null
        frame.titlePending = false
        frame.findViewWithTag<ProgressBar>("embedded-spinner")?.visibility = View.GONE
        frame.findViewWithTag<ProgressBar>("embedded-progress")?.visibility = View.INVISIBLE
        webView.visibility = View.VISIBLE
        return true
    }

    /**
     * Shows the page title for the main-frame [url] (null keeps the last known URL). A non-null
     * [title] replaces the remembered document title; null keeps it (for example after a
     * same-document location change).
     */
    // @spec CLIENT-087 CLIENT-088 CLIENT-097
    @JvmStatic
    fun updateTitle(webView: WebView, url: String?, title: String?) {
        val frame = webView.parent?.parent?.parent as? DigitalFortressFrame ?: return
        if (url != null) frame.currentUrl = url
        if (title != null) {
            frame.rawTitle = title
            frame.titlePending = false
        }
        val shown = frameTitle(frame.currentUrl, frame.rawTitle, frame.siteUrl, frame.issuerOrigin)
        val pageTitle = frame.findViewWithTag<TextView>("embedded-page-title") ?: return
        val divider = frame.findViewWithTag<TextView>("embedded-divider") ?: return
        val visibility = if (shown == null) View.GONE else View.VISIBLE
        pageTitle.text = shown.orEmpty()
        pageTitle.visibility = visibility
        divider.visibility = visibility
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

    private class FrameActionIcon(private val action: String) : Drawable() {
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

    private class DigitalFortressFrame(
        context: Context,
        val siteUrl: String,
        val issuerOrigin: String,
    ) : LinearLayout(context) {
        var currentUrl = ""
        var rawTitle: String? = null
        var titlePending = false
        var resetHistoryOnFinish = false
        var homeNavigationUrl: String? = null
        var activeLoadUrl: String? = null
        var loading = true
        val pullRefresh = PullRefresh(context)

        init { orientation = VERTICAL }

        fun applyTheme() {
            val dark = resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK == Configuration.UI_MODE_NIGHT_YES
            setBackgroundColor(Color.parseColor(if (dark) "#292929" else "#ffffff"))
            val foreground = Color.parseColor(if (dark) "#ffffff" else "#242424")
            val buttonFill = Color.parseColor(if (dark) "#1f1f1f" else "#f0f0f0")
            val border = Color.parseColor(if (dark) "#adadad" else "#616161")
            val focus = Color.parseColor(if (dark) "#96c6fa" else "#0f6cbd")
            val muted = Color.parseColor(if (dark) "#d6d6d6" else "#616161")
            val ripple = Color.parseColor(if (dark) "#5a5a5a" else "#d1d1d1")
            val density = resources.displayMetrics.density
            pullRefresh.setColorSchemeColors(focus)
            pullRefresh.setProgressBackgroundColorSchemeColor(if (dark) Color.parseColor("#1f1f1f") else Color.WHITE)
            fun colorText(parent: ViewGroup) {
                for (i in 0 until parent.childCount) {
                    val child = parent.getChildAt(i)
                    if (child is TextView) {
                        child.setTextColor(if (child.tag == "embedded-title") foreground else muted)
                    }

                    if (child is ProgressBar) child.indeterminateTintList = ColorStateList.valueOf(focus)
                    // @spec CLIENT-097 — no fill or border at rest; press ripple and focus ring only.
                    if (child is ImageButton) {
                        val ring = GradientDrawable().apply {
                            shape = GradientDrawable.OVAL
                            setColor(Color.TRANSPARENT)
                            setStroke((2 * density).toInt().coerceAtLeast(1), ColorStateList(
                                arrayOf(intArrayOf(android.R.attr.state_focused), intArrayOf()),
                                intArrayOf(focus, Color.TRANSPARENT),
                            ))
                        }
                        val mask = GradientDrawable().apply {
                            shape = GradientDrawable.OVAL
                            setColor(Color.WHITE)
                        }
                        child.background = RippleDrawable(ColorStateList.valueOf(ripple), ring, mask)
                        child.backgroundTintList = null
                        child.imageTintList = ColorStateList.valueOf(foreground)
                    }
                    if (child is Button) {
                        val padding = intArrayOf(child.paddingLeft, child.paddingTop, child.paddingRight, child.paddingBottom)
                        val shape = GradientDrawable().apply {
                            setColor(buttonFill)
                            cornerRadius = 4 * density
                            setStroke((2 * density).toInt().coerceAtLeast(1), ColorStateList(
                                arrayOf(intArrayOf(android.R.attr.state_focused), intArrayOf()),
                                intArrayOf(focus, border),
                            ))
                        }
                        child.background = RippleDrawable(ColorStateList.valueOf(ripple), shape, null)
                        child.backgroundTintList = null
                        child.setPadding(padding[0], padding[1], padding[2], padding[3])
                    }
                    if (child is ViewGroup && child !is WebView) colorText(child)
                }
            }
            colorText(this)
        }

        override fun onConfigurationChanged(newConfig: Configuration) {
            super.onConfigurationChanged(newConfig)
            applyTheme()
        }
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
