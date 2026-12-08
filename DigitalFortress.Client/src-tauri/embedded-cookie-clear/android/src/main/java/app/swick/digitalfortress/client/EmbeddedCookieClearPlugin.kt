package app.swick.digitalfortress.client

import android.app.Activity
import android.webkit.CookieManager
import android.webkit.WebView
import app.tauri.annotation.Command
import app.tauri.annotation.InvokeArg
import app.tauri.annotation.TauriPlugin
import app.tauri.plugin.Invoke
import app.tauri.plugin.Plugin
import app.tauri.plugin.JSObject
import app.tauri.plugin.Channel
import androidx.appcompat.app.AppCompatActivity
import org.json.JSONArray
import org.json.JSONObject

@InvokeArg
class OpenSiteArgs {
    lateinit var siteUrl: String
    lateinit var issuerOrigin: String
    lateinit var siteName: String
}

@InvokeArg
class HomeSiteArgs {
    lateinit var siteUrl: String
}

@InvokeArg
class OpenTabArgs {
    lateinit var siteId: String
    lateinit var siteUrl: String
    lateinit var issuerOrigin: String
    lateinit var siteName: String
}

@InvokeArg
class TabArgs {
    lateinit var siteId: String
}

@InvokeArg
class ReorderTabsArgs {
    lateinit var ids: List<String>
}

@InvokeArg
class RegisterTabListenerArgs {
    lateinit var channel: Channel
}

@InvokeArg
class TabWarningArgs {
    var warning: String? = null
}

@InvokeArg
class AuthorizedTabIdsArgs {
    lateinit var ids: List<String>
}

@TauriPlugin
class EmbeddedCookieClearPlugin(private val activity: Activity) : Plugin(activity) {
    private var mutationChannel: Channel? = null
    private var previewProtection: PrivatePreviewProtection? = null

    // @spec CLIENT-148
    override fun load(webView: WebView) {
        previewProtection = PrivatePreviewProtection(activity, webView)
    }

    // @spec CLIENT-146 CLIENT-147 CLIENT-148
    @Command
    fun protectPrivatePreview(invoke: Invoke) {
        control(invoke) { requireNotNull(previewProtection) { "Android preview protection is not ready." }.protect() }
    }

    // @spec CLIENT-149
    @Command
    fun finishPrivatePreview(invoke: Invoke) {
        activity.runOnUiThread {
            try {
                check(!EmbeddedSiteViewer.tabs().viewerVisible) { "The embedded viewer is still visible." }
                requireNotNull(previewProtection) { "Android preview protection is not ready." }
                    .release({ invoke.resolve() }, { invoke.reject(it) })
            } catch (error: Exception) {
                invoke.reject(error.message ?: "Could not release Android preview protection.")
            }
        }
    }

    // @spec CLIENT-126 CLIENT-128 CLIENT-129 CLIENT-130 CLIENT-133
    @Command
    fun registerTabListener(invoke: Invoke) {
        val args = invoke.parseArgs(RegisterTabListenerArgs::class.java)
        control(invoke) {
            mutationChannel = args.channel
            EmbeddedSiteViewer.setMutationChannel(args.channel)
        }
    }

    // @spec CLIENT-130 CLIENT-133
    @Command
    fun setTabWarning(invoke: Invoke) {
        val args = invoke.parseArgs(TabWarningArgs::class.java)
        control(invoke) { EmbeddedSiteViewer.setTabWarning(args.warning) }
    }

    // @spec CLIENT-126 CLIENT-133 CLIENT-139
    @Command
    fun setAuthorizedTabIds(invoke: Invoke) {
        val args = invoke.parseArgs(AuthorizedTabIdsArgs::class.java)
        control(invoke) { EmbeddedSiteViewer.setAuthorizedTabIds(args.ids.toSet()) }
    }

    override fun onDestroy(activity: AppCompatActivity) {
        previewProtection?.destroy()
        previewProtection = null
        mutationChannel?.let { EmbeddedSiteViewer.clearMutationChannel(it) }
        mutationChannel = null
        super.onDestroy(activity)
    }

    // @spec CLIENT-125 CLIENT-133
    @Command
    fun openTab(invoke: Invoke) {
        val args = invoke.parseArgs(OpenTabArgs::class.java)
        activity.runOnUiThread {
            EmbeddedSiteViewer.openTab(activity, args.siteId, args.siteUrl, args.issuerOrigin, args.siteName,
                { invoke.resolve() }, { invoke.reject(it) })
        }
    }

    // @spec CLIENT-126 CLIENT-133
    @Command
    fun selectTab(invoke: Invoke) {
        val args = invoke.parseArgs(TabArgs::class.java)
        activity.runOnUiThread {
            EmbeddedSiteViewer.selectTab(activity, args.siteId, { invoke.resolve() }, { invoke.reject(it) })
        }
    }

    // @spec CLIENT-128 CLIENT-133
    @Command
    fun closeTab(invoke: Invoke) {
        val args = invoke.parseArgs(TabArgs::class.java)
        control(invoke) { EmbeddedSiteViewer.closeTab(args.siteId) }
    }

    // @spec CLIENT-129 CLIENT-132
    @Command
    fun closeAllTabs(invoke: Invoke) {
        control(invoke) { EmbeddedSiteViewer.close() }
    }

    // @spec CLIENT-127
    @Command
    fun showCatalog(invoke: Invoke) {
        control(invoke) { EmbeddedSiteViewer.showCatalog() }
    }

    // @spec CLIENT-125 CLIENT-126 CLIENT-128 CLIENT-131
    @Command
    fun reorderTabs(invoke: Invoke) {
        val args = invoke.parseArgs(ReorderTabsArgs::class.java)
        control(invoke) { EmbeddedSiteViewer.reorderTabs(args.ids) }
    }

    // @spec CLIENT-126 CLIENT-130 CLIENT-133
    @Command
    fun tabs(invoke: Invoke) {
        activity.runOnUiThread {
            try {
                val snapshot = EmbeddedSiteViewer.tabs()
                val result = JSObject()
                result.put("tabs", JSONArray().apply {
                    snapshot.tabs.forEach { tab ->
                        put(JSONObject().put("id", tab.id).put("siteName", tab.siteName))
                    }
                })
                result.put("selectedId", snapshot.selectedId ?: JSONObject.NULL)
                result.put("closeAllRevision", snapshot.closeAllRevision)
                result.put("viewerVisible", snapshot.viewerVisible)
                invoke.resolve(result)
            } catch (error: Exception) {
                invoke.reject(error.message ?: "Could not read embedded website tabs.")
            }
        }
    }

    private fun control(invoke: Invoke, action: () -> Unit) {
        activity.runOnUiThread {
            try {
                action()
                invoke.resolve()
            } catch (error: Exception) {
                invoke.reject(error.message ?: "Could not control the embedded website tabs.")
            }
        }
    }

    // @spec CLIENT-051 CLIENT-066 CLIENT-070
    @Command
    fun openSite(invoke: Invoke) {
        val args = invoke.parseArgs(OpenSiteArgs::class.java)
        activity.runOnUiThread {
            EmbeddedSiteViewer.open(activity, args.siteUrl, args.issuerOrigin, args.siteName,
                { invoke.resolve() }, { invoke.reject(it) })
        }
    }

    // @spec CLIENT-053 CLIENT-070
    @Command
    fun closeSite(invoke: Invoke) {
        activity.runOnUiThread {
            try {
                EmbeddedSiteViewer.close()
                invoke.resolve()
            } catch (error: Exception) {
                invoke.reject(error.message ?: "Could not close the embedded site.")
            }
        }
    }

    // @spec CLIENT-122
    @Command
    fun homeSite(invoke: Invoke) {
        val args = invoke.parseArgs(HomeSiteArgs::class.java)
        activity.runOnUiThread {
            try {
                EmbeddedSiteViewer.home(args.siteUrl)
                invoke.resolve()
            } catch (error: Exception) {
                invoke.reject(error.message ?: "Could not return to the embedded site's home page.")
            }
        }
    }

    // @spec CLIENT-053
    @Command
    fun clearCookies(invoke: Invoke) {
        activity.runOnUiThread {
            try {
                val manager = CookieManager.getInstance()
                manager.removeAllCookies {
                    try {
                        manager.flush()
                        invoke.resolve()
                    } catch (error: Exception) {
                        invoke.reject(error.message ?: "Could not flush Android WebView cookies.")
                    }
                }
            } catch (error: Exception) {
                invoke.reject(error.message ?: "Could not clear Android WebView cookies.")
            }
        }
    }
}
