package app.swick.digitalfortress.client

import android.content.Context
import android.graphics.Typeface
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.ImageButton
import android.widget.LinearLayout
import android.widget.ScrollView
import androidx.core.view.ViewCompat

/**
 * The app-owned overview of open tabs. An embedded-site viewer shares one overview across its tab
 * frames; the selected frame hosts it in place of the remote page.
 */
// @spec CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-129
class TabOverview(
    context: Context,
    catalog: () -> Unit,
    closeAll: (() -> Unit)?,
) : ScrollView(context) {
    /** The focused tab control: the tab's select button, or its close button when [close]. */
    data class Focus(val id: String, val close: Boolean)

    private class Row(val select: Button, val close: ImageButton)

    /** Whether the overview offers Catalog and Close all, so frames show a tab switcher for it. */
    val managesTabs = closeAll != null

    private val list = LinearLayout(context).apply {
        tag = "embedded-tab-list"
        orientation = LinearLayout.VERTICAL
    }
    private val rows = linkedMapOf<String, Row>()

    init {
        tag = "embedded-tabs"
        isFillViewport = true
        visibility = View.GONE
        val padding = (12 * resources.displayMetrics.density).toInt()
        addView(LinearLayout(context).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(padding, padding, padding, padding)
            addView(list)
            if (closeAll != null) addView(LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                addView(Button(context).apply {
                    tag = "embedded-catalog"
                    text = "Catalog"
                    setOnClickListener { EmbeddedFrame.control(context, catalog) }
                }, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
                addView(Button(context).apply {
                    tag = "embedded-close-all"
                    text = "Close all"
                    setOnClickListener { EmbeddedFrame.control(context, closeAll) }
                }, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
            })
        })
    }

    // @spec CLIENT-126 CLIENT-128
    fun update(
        tabs: List<TabInfo>, selectedId: String?,
        onSelect: (String) -> Unit, onClose: (String) -> Unit,
    ) {
        val focus = focusedControl()
        val previousIds = rows.keys.toList()
        list.removeAllViews()
        rows.clear()
        val size = (44 * resources.displayMetrics.density).toInt()
        tabs.forEach { tab ->
            val selected = tab.id == selectedId
            val label = Button(context).apply {
                tag = "embedded-tab:${tab.id}"
                text = tab.siteName
                contentDescription = "Select ${tab.siteName}"
                isSelected = selected
                ViewCompat.setStateDescription(this, if (selected) "Selected" else "Not selected")
                setTypeface(typeface, if (selected) Typeface.BOLD else Typeface.NORMAL)
                setOnClickListener { EmbeddedFrame.control(context) { onSelect(tab.id) } }
            }
            val closeButton = ImageButton(context).apply {
                tag = "embedded-tab-close:${tab.id}"
                contentDescription = "Close ${tab.siteName}"
                setImageDrawable(EmbeddedFrame.FrameActionIcon("close"))
                minimumWidth = size
                minimumHeight = size
                setOnClickListener { EmbeddedFrame.control(context) { onClose(tab.id) } }
            }
            list.addView(LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                addView(label, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
                addView(closeButton)
            })
            rows[tab.id] = Row(label, closeButton)
        }
        applyTheme()
        restoreFocus(focus, previousIds)
    }

    fun focusedControl(): Focus? {
        val focused = findFocus() ?: return null
        return rows.entries.firstNotNullOfOrNull { (id, row) ->
            when {
                focused === row.select -> Focus(id, false)
                focused === row.close -> Focus(id, true)
                else -> null
            }
        }
    }

    /** Refocuses the same control, else the next tab's, else the nearest previous tab's. */
    // @spec CLIENT-126 CLIENT-128
    fun restoreFocus(focus: Focus?, previousIds: List<String>) {
        if (focus == null) return
        val index = previousIds.indexOf(focus.id)
        val fallbacks = if (index >= 0) {
            previousIds.drop(index + 1) + previousIds.take(index).asReversed()
        } else emptyList()
        val row = (listOf(focus.id) + fallbacks).firstNotNullOfOrNull { rows[it] } ?: return
        (if (focus.close) row.close else row.select).requestFocus()
    }

    fun focusFirst() {
        rows.values.firstOrNull()?.select?.requestFocus()
    }

    fun applyTheme() {
        EmbeddedFrame.styleControls(this, EmbeddedFrame.Palette(context))
    }
}
