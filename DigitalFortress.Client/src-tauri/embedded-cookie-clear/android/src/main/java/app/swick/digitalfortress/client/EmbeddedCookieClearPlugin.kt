package app.swick.digitalfortress.client

import android.app.Activity
import android.webkit.CookieManager
import app.tauri.annotation.Command
import app.tauri.annotation.InvokeArg
import app.tauri.annotation.TauriPlugin
import app.tauri.plugin.Invoke
import app.tauri.plugin.Plugin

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

@TauriPlugin
class EmbeddedCookieClearPlugin(private val activity: Activity) : Plugin(activity) {
    // @spec CLIENT-051 CLIENT-066 CLIENT-070
    @Command
    fun openSite(invoke: Invoke) {
        val args = invoke.parseArgs(OpenSiteArgs::class.java)
        activity.runOnUiThread {
            EmbeddedSiteActivity.open(activity, args.siteUrl, args.issuerOrigin, args.siteName,
                { invoke.resolve() }, { invoke.reject(it) })
        }
    }

    // @spec CLIENT-053 CLIENT-070
    @Command
    fun closeSite(invoke: Invoke) {
        activity.runOnUiThread {
            try {
                EmbeddedSiteActivity.close()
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
                EmbeddedSiteActivity.home(args.siteUrl)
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
